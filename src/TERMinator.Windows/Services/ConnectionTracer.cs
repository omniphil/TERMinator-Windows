using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using TERMinator.Windows.Models;

namespace TERMinator.Windows.Services;

/// <summary>
/// Narrates a connection attempt for the connecting overlay: which stage it has reached and how long it has sat
/// there, so a board that doesn't answer shows where it stalled. It only observes and never opens its own
/// connection to the board:
/// <list type="bullet">
/// <item>resolve: its own DNS lookup of the host, for display (the native connect resolves independently)</item>
/// <item>tcp: this process's row in the Windows TCP table, SYN sent vs established</item>
/// <item>handshake: once established, TLS / SSH / WebSocket negotiation until the native connect returns</item>
/// </list>
/// Lines the native side writes to its debug log (SSH steps, error messages) are streamed in as they appear.
/// Create it, <see cref="Start"/> it and <see cref="Complete"/> it on the UI thread.
/// </summary>
public sealed class ConnectionTracer
{
    public enum LineKind { Command, Info, Success, Error }

    private enum Stage { Resolve, Tcp, Handshake, Done }

    private const int TcpStateSynSent = 3;
    private const int TcpStateEstablished = 5;

    private readonly SavedConnection _connection;
    private readonly Action<string, LineKind> _log;
    private readonly Action<string> _setStatus;
    private readonly DispatcherTimer _timer;
    private readonly Stopwatch _stageClock = new();
    private readonly HashSet<IPAddress> _addresses = [];
    private Stage _stage = Stage.Resolve;
    private string _stageLabel = string.Empty;
    private bool _synSentLogged;
    private int _nativeLogSeen;

    public ConnectionTracer(SavedConnection connection, Action<string, LineKind> log, Action<string> setStatus)
    {
        _connection = connection;
        _log = log;
        _setStatus = setStatus;
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(200) };
        _timer.Tick += (_, _) => Tick();
    }

    /// <summary>Starts narrating. Call just before the native connect is started.</summary>
    public void Start()
    {
        // Only this attempt's native lines (the native connect clears the log again itself, which is harmless)
        try
        {
            NativeBridge.syncterm_clear_ssh_debug_log();
        }
        catch (EntryPointNotFoundException)
        {
        }
        _nativeLogSeen = 0;

        _log($"dial {_connection.Host}:{_connection.Port} --proto {ProtocolName(_connection.Protocol)}", LineKind.Command);
        EnterStage(Stage.Resolve, $"resolve {_connection.Host}");
        _timer.Start();
        _ = ResolveAsync();
    }

    /// <summary>Stops narrating and writes the outcome. Safe to call more than once; only the first call counts.</summary>
    public void Complete(bool success, bool timedOut, bool cancelled)
    {
        if (_stage == Stage.Done)
            return;

        _timer.Stop();
        PumpNativeLog();
        string stuckAt = _stageLabel;
        double seconds = _stageClock.Elapsed.TotalSeconds;
        _stage = Stage.Done;

        if (success)
        {
            _log("CONNECT", LineKind.Success);
            _setStatus("[online]");
        }
        else if (cancelled)
        {
            _log("aborted by user", LineKind.Info);
            _setStatus($"[aborted during: {stuckAt}]");
        }
        else
        {
            string why = timedOut ? $"no response after {seconds:0.0}s" : $"failed after {seconds:0.0}s";
            _log($"NO CARRIER: stuck at {stuckAt} ({why})", LineKind.Error);
            _setStatus($"[stuck at: {stuckAt}]");
        }
    }

    private async Task ResolveAsync()
    {
        var clock = Stopwatch.StartNew();
        try
        {
            IPAddress[] found = IPAddress.TryParse(_connection.Host, out var literal)
                ? [literal]
                : await Dns.GetHostAddressesAsync(_connection.Host);

            if (_stage != Stage.Resolve)
                return; // the native connect already moved on or finished

            foreach (var address in found)
                _addresses.Add(Normalize(address));

            string shown = string.Join(", ", found.Take(3).Select(a => a.ToString())) + (found.Length > 3 ? ", ..." : string.Empty);
            _log($"  -> {shown} ({clock.ElapsedMilliseconds} ms)", LineKind.Info);

            string target = found.Length > 0 ? found[0].ToString() : _connection.Host;
            EnterStage(Stage.Tcp, $"open tcp {FormatEndpoint(target, _connection.Port)}");
        }
        catch (Exception ex) when (ex is SocketException or ArgumentException)
        {
            if (_stage != Stage.Resolve)
                return;
            // Stay on the resolve stage: the native connect will fail on the same lookup
            _log($"  !! lookup failed: {ex.Message}", LineKind.Error);
        }
    }

    private void EnterStage(Stage stage, string command)
    {
        _stage = stage;
        _stageLabel = command;
        _stageClock.Restart();
        _log(command, LineKind.Command);
        UpdateStatus();
    }

    private void Tick()
    {
        PumpNativeLog();
        if (_stage == Stage.Tcp)
            CheckTcp();
        if (_stage != Stage.Done)
            UpdateStatus();
    }

    private void UpdateStatus() =>
        _setStatus($"[{_stageLabel}]  {_stageClock.Elapsed.TotalSeconds:0.0}s");

    private void CheckTcp()
    {
        int? state = FindTcpState(_connection.Port, _addresses);
        if (state == TcpStateEstablished)
        {
            _log($"  established ({_stageClock.ElapsedMilliseconds} ms)", LineKind.Success);
            EnterStage(Stage.Handshake, HandshakeCommand(_connection.Protocol));
        }
        else if (state == TcpStateSynSent && !_synSentLogged)
        {
            _synSentLogged = true;
            _log("  SYN sent, waiting for an answer", LineKind.Info);
        }
    }

    /// <summary>Streams whole new lines from the native debug log (SSH steps, error messages).</summary>
    private void PumpNativeLog()
    {
        string text = ConnectionManager.GetSshDebugLog();
        if (text.Length < _nativeLogSeen)
            _nativeLogSeen = 0; // the native connect cleared it

        int end = text.LastIndexOf('\n');
        if (end < _nativeLogSeen)
            return; // nothing new, or only a partial line so far

        foreach (var rawLine in text.Substring(_nativeLogSeen, end + 1 - _nativeLogSeen).Split('\n'))
        {
            string line = rawLine.Trim();
            // The bridge's attempt header repeats what the dial line already says
            if (line.Length == 0 || line.StartsWith("===") || line.StartsWith("Host:") || line.StartsWith("Username:"))
                continue;

            bool isError = line.Contains("ERROR", StringComparison.OrdinalIgnoreCase)
                           || line.StartsWith("[uifcmsg", StringComparison.Ordinal)
                           || line.StartsWith("[error]", StringComparison.Ordinal);
            _log("  " + line, isError ? LineKind.Error : LineKind.Info);
        }
        _nativeLogSeen = end + 1;
    }

    private static string ProtocolName(ConnectionProtocol protocol) => protocol switch
    {
        ConnectionProtocol.SSH => "ssh",
        ConnectionProtocol.TelnetS => "telnets",
        ConnectionProtocol.WebSocket => "ws",
        ConnectionProtocol.SecureWebSocket => "wss",
        ConnectionProtocol.Raw => "raw",
        _ => "telnet"
    };

    private static string HandshakeCommand(ConnectionProtocol protocol) => protocol switch
    {
        ConnectionProtocol.TelnetS => "tls handshake",
        ConnectionProtocol.SSH => "ssh handshake + login",
        ConnectionProtocol.SecureWebSocket => "tls handshake + websocket upgrade",
        ConnectionProtocol.WebSocket => "websocket upgrade",
        ConnectionProtocol.Raw => "raw session",
        _ => "telnet session"
    };

    private static string FormatEndpoint(string host, int port) =>
        host.Contains(':') ? $"[{host}]:{port}" : $"{host}:{port}";

    private static IPAddress Normalize(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    // ---------------------------------------------------------------- Windows TCP table

    [DllImport("iphlpapi.dll")]
    private static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool sort, int addressFamily,
                                                   int tableClass, uint reserved);

    private const int AfInet = 2;
    private const int AfInet6 = 23;
    private const int TcpTableOwnerPidAll = 5;
    private const int Tcp4RowSize = 24;  // MIB_TCPROW_OWNER_PID
    private const int Tcp6RowSize = 56;  // MIB_TCP6ROW_OWNER_PID

    /// <summary>
    /// State of this process's TCP connection to the board (IPv4 or IPv6), or null if no such row exists yet.
    /// Established wins if there are several candidates (e.g. the native connect trying more than one address).
    /// </summary>
    private static int? FindTcpState(int port, HashSet<IPAddress> remotes)
    {
        int pid = Environment.ProcessId;
        int? v4 = ScanTcpTable(AfInet, port, pid, remotes);
        if (v4 == TcpStateEstablished)
            return v4;
        return ScanTcpTable(AfInet6, port, pid, remotes) ?? v4;
    }

    private static int? ScanTcpTable(int family, int port, int pid, HashSet<IPAddress> remotes)
    {
        int size = 0;
        GetExtendedTcpTable(IntPtr.Zero, ref size, false, family, TcpTableOwnerPidAll, 0);
        if (size <= 0)
            return null;

        IntPtr buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (GetExtendedTcpTable(buffer, ref size, false, family, TcpTableOwnerPidAll, 0) != 0)
                return null;

            int count = Marshal.ReadInt32(buffer);
            int? found = null;
            for (int i = 0; i < count; i++)
            {
                int state, owner, remotePort;
                IPAddress remote;
                if (family == AfInet)
                {
                    IntPtr row = buffer + 4 + i * Tcp4RowSize;
                    state = Marshal.ReadInt32(row, 0);
                    remote = new IPAddress((uint)Marshal.ReadInt32(row, 12));
                    remotePort = PortFromNetworkOrder(Marshal.ReadInt32(row, 16));
                    owner = Marshal.ReadInt32(row, 20);
                }
                else
                {
                    IntPtr row = buffer + 4 + i * Tcp6RowSize;
                    var bytes = new byte[16];
                    Marshal.Copy(row + 24, bytes, 0, 16);
                    remote = new IPAddress(bytes);
                    remotePort = PortFromNetworkOrder(Marshal.ReadInt32(row, 44));
                    state = Marshal.ReadInt32(row, 48);
                    owner = Marshal.ReadInt32(row, 52);
                }

                if (owner != pid || remotePort != port)
                    continue;
                if (remotes.Count > 0 && !remotes.Contains(Normalize(remote)))
                    continue;
                if (state == TcpStateEstablished)
                    return state;
                found ??= state;
            }
            return found;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static int PortFromNetworkOrder(int raw) => ((raw & 0xFF) << 8) | ((raw >> 8) & 0xFF);
}

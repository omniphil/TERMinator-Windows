using System.Text.Json.Serialization;

namespace TERMinator.Windows.Models;

public class SavedConnection
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string Name { get; set; } = string.Empty;
    public string Host { get; set; } = string.Empty;
    public int Port { get; set; } = 23;
    public ConnectionProtocol Protocol { get; set; } = ConnectionProtocol.Telnet;
    public string? Username { get; set; }
    public bool SaveCredentials { get; set; }
    public string? FontName { get; set; }
    public int ScreenMode { get; set; }
    public int SortOrder { get; set; }
    public DateTime LastConnected { get; set; }
    public string? SnapshotPath { get; set; }

    [JsonIgnore]
    public string SnapshotImagePath => SnapshotPath ?? "/Assets/snapshots/no_snapshot.png";

    [JsonIgnore]
    public string DisplayAddress => Port == GetDefaultPort(Protocol)
        ? Host
        : $"{Host}:{Port}";

    public static int GetDefaultPort(ConnectionProtocol protocol) => protocol switch
    {
        ConnectionProtocol.Telnet => 23,
        ConnectionProtocol.SSH => 22,
        ConnectionProtocol.TelnetS => 992,
        _ => 23
    };

    public int GetNativeProtocol() => Protocol switch
    {
        ConnectionProtocol.Telnet => Services.NativeBridge.CONN_TYPE_TELNET,
        ConnectionProtocol.SSH => Services.NativeBridge.CONN_TYPE_SSH,
        ConnectionProtocol.TelnetS => Services.NativeBridge.CONN_TYPE_TELNETS,
        _ => Services.NativeBridge.CONN_TYPE_TELNET
    };
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ConnectionProtocol
{
    Telnet,
    SSH,
    TelnetS
}

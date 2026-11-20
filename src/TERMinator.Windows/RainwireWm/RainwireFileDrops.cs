using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using TERMinator.Windows.Controls;

namespace TERMinator.Windows.RainwireWm;

/// <summary>
/// Rainwire file drops (files=1; Rainwire docs/WINDOWS.md "File drops", docs/FILES_GFX.md "Step 3d"), the
/// terminal's side, for both places files can be dropped:
///   - desk windows (checklist item 13): OS files dropped on a Rainwire window or the desktop, and a file row dragged
///     out of a window and let go on the OS;
///   - the Files TRACE module (module id rwfiles): OS files dropped on its picture, and a row dragged out of it once
///     the board armed it with DragFile;
///   - Files as a Rainwire scene (scenes version 5, Controls/RainwireSceneFiles.cs): the same, module=rwfiles with
///     scene=&lt;block&gt; added: files dropped on a P_DROP block, a P_DRAG row taken out of the window.
///
/// In: one FileOffer per file; the paths are kept by n. FileGo names the ones to send: the next ZMODEM upload the
/// board starts (its ZRINIT after Suspend) sends exactly those, in that order, with no file picker. FileNo shows its
/// reason. A batch nobody answers is forgotten after 2 minutes. One batch at a time (FileGo carries no batch id).
///
/// Out: the OS drag is an OsFileDrag (virtual file). Let go on a target: DropOut. FileGet arms the next ZMODEM
/// download into a fresh temporary folder, with no dialog but the TransferDialog's progress; the target's request
/// for the bytes waits (pumping the dispatcher) until it's there. FileNo: the reason, and the target gets nothing.
/// </summary>
public sealed class RainwireFileDrops
{
    public const string FilesModule = "rwfiles";
    private static readonly TimeSpan BatchLife = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan ArmLife = TimeSpan.FromSeconds(60);

    private readonly WmSession _session;
    private readonly RainwireDeskLayer _desk;
    private readonly Func<string, EngineHostLayer?> _moduleLayer;
    private readonly Action<string> _toast;
    private readonly Action<string[]> _runSend;
    private readonly Action<string, Action<bool>> _runReceive;
    private readonly Dispatcher _dispatcher;

    // ---- in ----
    private sealed class Batch
    {
        public required string[] Paths;
        public readonly HashSet<int> Answered = new();
        public DateTime At = DateTime.UtcNow;
    }
    private Batch? _batch;
    private string[]? _pendingSend;
    private DateTime _pendingSendAt;

    // ---- out ----
    private enum OutState { Dragging, DropSent, Got, Receiving, Done, Failed }
    private sealed class Out
    {
        public string Name = "";
        public long Size = -1;
        public bool NameKnown;          // from DragFile or FileGet, not a guess from the drag label
        public OutState State = OutState.Dragging;
        public DateTime StateAt = DateTime.UtcNow;
        public string? TempDir;
        public string? FilePath;
    }
    private Out? _out;
    private (string Name, long Size, DateTime At)? _armed;   // DragFile ok=1 for the Files module
    private bool _osDragging;

    private readonly List<(string Text, DateTime At)> _reasons = new();
    private Controls.RainwireMenu? _scene;   // Rainwire's own menus and scenes (Files as a scene)
    private readonly DispatcherTimer _tidy;

    /// <param name="session">The window protocol (its file verbs come in and out of windowed mode).</param>
    /// <param name="desk">The desk layer, for drop targets and drags out of windows.</param>
    /// <param name="moduleLayer">The running TRACE module's layer by id, or null.</param>
    /// <param name="toast">Shows a short message (FileNo reasons).</param>
    /// <param name="runSend">Runs the ZMODEM send of these paths now (the board's ZRINIT has arrived).</param>
    /// <param name="runReceive">Runs the ZMODEM receive into this folder now; calls back true when it finished whole.</param>
    public RainwireFileDrops(WmSession session, RainwireDeskLayer desk, Func<string, EngineHostLayer?> moduleLayer,
        Action<string> toast, Action<string[]> runSend, Action<string, Action<bool>> runReceive)
    {
        _session = session;
        _desk = desk;
        _moduleLayer = moduleLayer;
        _toast = toast;
        _runSend = runSend;
        _runReceive = runReceive;
        _dispatcher = Dispatcher.CurrentDispatcher;

        session.FileGo += OnFileGo;
        session.FileNo += OnFileNo;
        session.FileGet += OnFileGet;
        session.DragFile += OnDragFile;
        desk.DragOutOfWindow = DeskDragOut;

        _tidy = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _tidy.Tick += (_, _) => Tidy();
        _tidy.Start();
        _ = Task.Run(() => CleanTemp(TimeSpan.FromHours(12)));
    }

    /// <summary>Handles the window protocol messages queued so far (RainwireDesk.PollNow).</summary>
    public Action? DrainMessages { get; set; }

    /// <summary>A module layer opened: watch it for drags leaving the window.</summary>
    public void ModuleLayerOpened(string id, EngineHostLayer layer)
    {
        if (!string.Equals(id, FilesModule, StringComparison.OrdinalIgnoreCase))
            return;
        layer.PointerLeftWindow += l =>
        {
            if (Armed() is { } a)
                ModuleDragOut(l, a.Name, a.Size);
        };
    }

    /// <summary>Files as a scene: its drop targets and dragged rows go the module's way.</summary>
    public void AttachScene(Controls.RainwireMenu menu)
    {
        _scene = menu;
        menu.SceneDragLeftWindow += (m, row) =>
        {
            if (Armed() is { } a)
                SceneDragOut(m, row, a.Name, a.Size);
        };
        _session.DragFileScene += OnDragFileScene;
    }

    /// <summary>The OS drag left TERMinator, or ended: the scene's drop target goes dark.</summary>
    public void DragLeft() => _scene?.SceneDropHover(0);

    /// <summary>The connection went: forget everything.</summary>
    public void Reset()
    {
        _batch = null;
        _pendingSend = null;
        _armed = null;
        if (_out is { State: not (OutState.Done or OutState.Failed) } o)
            SetOut(o, OutState.Failed);
        _out = null;
    }

    private void Tidy()
    {
        var now = DateTime.UtcNow;
        if (_batch != null && now - _batch.At > BatchLife)
            _batch = null;
        if (_pendingSend != null && now - _pendingSendAt > BatchLife)
            _pendingSend = null;
        if (_armed is { } a && now - a.At > ArmLife)
            _armed = null;
        // A drop the board never answered, or a FileGet whose transfer never started
        if (_out is { } o && ((o.State == OutState.DropSent && now - o.StateAt > TimeSpan.FromSeconds(45))
                              || (o.State == OutState.Got && now - o.StateAt > TimeSpan.FromSeconds(90))))
        {
            SetOut(o, OutState.Failed);
            _toast("The board didn't send the file");
        }
    }

    private void ShowReason(string reason)
    {
        if (reason.Length == 0)
            return;
        var now = DateTime.UtcNow;
        _reasons.RemoveAll(r => now - r.At > TimeSpan.FromSeconds(6));
        _reasons.Add((reason, now));
        _toast(string.Join("\n", _reasons.TakeLast(4).Select(r => r.Text)));
    }

    // ================================================================
    // In: OS files dropped on a window, the desktop or the Files module
    // ================================================================

    private enum Target { None, Module, Desk, Scene }

    private (Target Kind, EngineHostLayer? Layer, int Id, int X, int Y) TargetAt(DragEventArgs e)
    {
        if (_scene != null && _scene.SceneDropTarget(e) is var sid and > 0)   // Files as a scene: a P_DROP block
        {
            var p = e.GetPosition(_scene);
            return (Target.Scene, null, sid, (int)p.X, (int)p.Y);
        }
        var layer = _moduleLayer(FilesModule);
        if (layer is { IsVisible: true } && layer.FramePoint(e, out int fx, out int fy))
            return (Target.Module, layer, 0, fx, fy);
        if (_session.Active && !_session.Suspended && _desk.IsVisible)
        {
            var (to, x, y) = _desk.DropTarget(e.GetPosition(_desk));
            return (Target.Desk, null, to, x, y);
        }
        return (Target.None, null, 0, 0, 0);
    }

    /// <summary>DragEnter/DragOver with files: whether they can be dropped here (a scene's target lit while so).</summary>
    public bool CanTake(DragEventArgs e)
    {
        var t = _osDragging ? default : TargetAt(e);
        _scene?.SceneDropHover(t.Kind == Target.Scene ? (ushort)t.Id : (ushort)0);
        return !_osDragging && t.Kind != Target.None;
    }

    /// <summary>Files dropped from the OS. True when they were ours to take (offered, or refused with a reason).</summary>
    public bool Drop(DragEventArgs e, string[] dropped)
    {
        var t = TargetAt(e);
        _scene?.SceneDropHover(0);
        if (t.Kind == Target.None || _osDragging)
            return false;
        if (_batch != null && DateTime.UtcNow - _batch.At < BatchLife)
        {
            _toast("Still waiting on the board for the last files dropped");
            return true;
        }
        if (_pendingSend != null || _out is { State: OutState.Got or OutState.Receiving })
        {
            _toast("A transfer is waiting to start: drop the files again after it");
            return true;
        }
        var paths = new List<string>();
        int folders = 0;
        foreach (var p in dropped)
        {
            if (File.Exists(p))
                paths.Add(p);
            else if (Directory.Exists(p))
                folders++;
        }
        if (paths.Count == 0)
        {
            _toast(folders > 0 ? "Folders can't be uploaded: drop the files in them" : "Nothing to upload");
            return true;
        }
        if (folders > 0)
            _toast("Folders were left out: only files can be uploaded");
        _batch = new Batch { Paths = paths.ToArray() };
        string? module = t.Kind is Target.Module or Target.Scene ? FilesModule : null;
        int scene = t.Kind == Target.Scene ? t.Id : 0;
        for (int i = 0; i < paths.Count; i++)
        {
            long size;
            try { size = new FileInfo(paths[i]).Length; }
            catch { size = 0; }
            _session.FileOffer(i + 1, paths.Count, scene > 0 ? 0 : t.Id, module, t.X, t.Y, Path.GetFileName(paths[i]), size, scene);
        }
        return true;
    }

    private void OnFileGo(IReadOnlyList<int> ns)
    {
        var b = _batch;
        if (b == null)
            return;
        var send = new List<string>();
        foreach (int n in ns)
        {
            if (n < 1 || n > b.Paths.Length || !b.Answered.Add(n))
                continue;
            send.Add(b.Paths[n - 1]);
        }
        if (b.Answered.Count >= b.Paths.Length)
            _batch = null;
        if (send.Count == 0)
            return;
        _pendingSend = send.ToArray();
        _pendingSendAt = DateTime.UtcNow;
    }

    private void OnFileNo(int n, int from, string reason)
    {
        if (n > 0 && from < 0)
        {
            if (_batch is { } b && n <= b.Paths.Length)
            {
                b.Answered.Add(n);
                if (b.Answered.Count >= b.Paths.Length)
                    _batch = null;
            }
            ShowReason(reason.Length > 0 ? reason : "A file was refused");
            return;
        }
        // The answer to a DropOut
        if (_out is { State: OutState.DropSent or OutState.Dragging } o)
            SetOut(o, OutState.Failed);
        ShowReason(reason.Length > 0 ? reason : "That file can't be downloaded");
    }

    // ================================================================
    // ZMODEM: the board's transfer starts; run it with no picker
    // ================================================================

    /// <summary>
    /// ZMODEM auto-detect fired (-100 the board sends, -101 it receives). True when a file drop owns this transfer
    /// (it then runs without asking); false for a normal transfer.
    /// </summary>
    public bool HandleZmodem(int direction)
    {
        DrainMessages?.Invoke();   // FileGo / FileGet came just before the transfer: take them first
        if (direction == -101 && _pendingSend is { } paths)
        {
            _pendingSend = null;
            _runSend(paths);
            return true;
        }
        if (direction == -100 && _out is { State: OutState.Got } o)
        {
            string dir = Path.Combine(TempRoot, Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(dir);
            }
            catch (Exception ex)
            {
                Debug.WriteLine("RainwireFileDrops: temp folder: " + ex.Message);
                SetOut(o, OutState.Failed);
                return false;   // the normal download dialog takes it instead
            }
            o.TempDir = dir;
            SetOut(o, OutState.Receiving);
            _runReceive(dir, ok =>
            {
                if (_out != o || o.State != OutState.Receiving)
                    return;
                string? file = null;
                try
                {
                    file = new DirectoryInfo(dir).GetFiles().OrderByDescending(f => f.Length).FirstOrDefault()?.FullName;
                }
                catch { }
                if (ok && file != null)
                {
                    o.FilePath = file;
                    SetOut(o, OutState.Done);
                }
                else
                {
                    SetOut(o, OutState.Failed);
                    _toast($"{o.Name} didn't arrive");
                }
            });
            return true;
        }
        return false;
    }

    private static string TempRoot => Path.Combine(Path.GetTempPath(), "TERMinator-drops");

    /// <summary>Removes received drop files older than age (Explorer has long since copied them).</summary>
    private static void CleanTemp(TimeSpan age)
    {
        try
        {
            if (!Directory.Exists(TempRoot))
                return;
            foreach (var d in new DirectoryInfo(TempRoot).GetDirectories())
                if (DateTime.UtcNow - d.CreationTimeUtc > age)
                    try { d.Delete(true); } catch { /* still open: next time */ }
        }
        catch { }
    }

    // ================================================================
    // Out: a drag leaves the window and is let go on the OS
    // ================================================================

    private (string Name, long Size)? Armed() =>
        _armed is { } a && DateTime.UtcNow - a.At <= ArmLife ? (a.Name, a.Size) : null;

    private void OnDragFile(string module, bool ok, string name, long size, string reason)
    {
        if (!string.Equals(module, FilesModule, StringComparison.OrdinalIgnoreCase))
            return;
        if (!ok || name.Length == 0)
        {
            _armed = null;
            return;   // the module shows the reason itself
        }
        _armed = (name, size, DateTime.UtcNow);
        // The pointer may already be outside, the button still down. Not from inside the WM poll's tick: the OS
        // drag is a modal loop, and the poll has to keep running under it.
        _dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (Armed() is { } a && _moduleLayer(FilesModule) is { } layer && layer.LeftHeldOutsideWindow())
                ModuleDragOut(layer, a.Name, a.Size);
        });
    }

    /// <summary>DragFile for a scene's row: the label by the pointer (or the drag ends), and the OS drag at once when
    /// the pointer is already outside with the button down.</summary>
    private void OnDragFileScene(int row, bool ok, string label, string hint)
    {
        if (_scene is not { } menu)
            return;
        menu.SceneDragAnswer((ushort)row, ok, label, hint);
        if (!ok)
            return;
        _dispatcher.BeginInvoke(DispatcherPriority.Input, () =>   // not from inside the WM poll's tick (OnDragFile)
        {
            if (Armed() is { } a && menu.SceneDragRow == row && menu.SceneDragHeldOutside())
                SceneDragOut(menu, (ushort)row, a.Name, a.Size);
        });
    }

    private void SceneDragOut(Controls.RainwireMenu menu, ushort row, string name, long size)
    {
        if (_osDragging)
            return;
        _armed = null;   // one drag per arming
        RunOsDrag(name, size, nameKnown: true, () => _session.DropOutModule(FilesModule, row),
            before: menu.SceneBeginExternalDrag, after: menu.SceneEndExternalDrag);
    }

    private void ModuleDragOut(EngineHostLayer layer, string name, long size)
    {
        if (_osDragging)
            return;
        _armed = null;   // one drag per arming
        RunOsDrag(name, size, nameKnown: true, () => _session.DropOutModule(FilesModule),
            before: layer.BeginExternalDrag, after: layer.EndExternalDrag);
    }

    /// <summary>A desk window's drag (DragInfo ok) left the TERMinator window: the OS drag. True if it ran.</summary>
    private bool DeskDragOut(int from, int x, int y, string label)
    {
        if (_osDragging)
            return false;
        string guess = SafeName(label);
        RunOsDrag(guess, -1, nameKnown: false, () => _session.DropOut(from, x, y), before: null, after: null);
        return true;
    }

    private void RunOsDrag(string name, long size, bool nameKnown, Action sendDropOut, Action? before, Action? after)
    {
        if (_out is { State: OutState.DropSent or OutState.Got or OutState.Receiving })
        {
            _toast("Another file is still on its way: try again when it's done");
            return;
        }
        var o = new Out { Name = name, Size = size, NameKnown = nameKnown };
        _out = o;
        var drag = new OsFileDrag
        {
            Describe = dropping => Describe(o, dropping),
            Contents = () => Contents(o),
            Dropped = () =>
            {
                if (_out != o)
                    return;
                SetOut(o, OutState.DropSent);
                sendDropOut();
            },
            Finished = () => _ = Task.Run(() => CleanTemp(TimeSpan.FromMinutes(10))),
        };
        _osDragging = true;
        before?.Invoke();
        bool dropped;
        try
        {
            dropped = drag.Run();
        }
        finally
        {
            _osDragging = false;
            after?.Invoke();
        }
        if (!dropped && o.State == OutState.Dragging && _out == o)
            _out = null;   // let go back in TERMinator, or cancelled: nothing was sent
    }

    private void OnFileGet(int from, string name, long size)
    {
        if (_out is not { State: OutState.DropSent } o)
            return;   // nothing waiting (the drag's target gave up): the board's transfer gets the normal dialog
        if (SafeName(name) is { Length: > 0 } real && real != "download")
        {
            o.Name = real;
            o.NameKnown = true;
        }
        if (size >= 0)
            o.Size = size;
        SetOut(o, OutState.Got);
    }

    private void SetOut(Out o, OutState state)
    {
        o.State = state;
        o.StateAt = DateTime.UtcNow;
    }

    private (string, long) Describe(Out o, bool dropping)
    {
        // At the drop, a desk drag waits for the board's FileGet so the file lands under its real name
        if (dropping && !o.NameKnown)
            Wait(() => o.State is not (OutState.Dragging or OutState.DropSent), TimeSpan.FromSeconds(30));
        return (o.State == OutState.Failed && dropping ? "" : o.Name, o.Size);
    }

    private string? Contents(Out o)
    {
        Wait(() => o.State is OutState.Done or OutState.Failed || _out != o, Timeout.InfiniteTimeSpan);
        return o.State == OutState.Done ? o.FilePath : null;
    }

    /// <summary>
    /// Waits for done on the UI thread without blocking it: a nested dispatcher frame, so the WM poll, the ZMODEM
    /// auto-detect and the TransferDialog keep running. Called from inside OLE's GetData.
    /// </summary>
    private void Wait(Func<bool> done, TimeSpan timeout)
    {
        if (done())
            return;
        var until = timeout == Timeout.InfiniteTimeSpan ? DateTime.MaxValue : DateTime.UtcNow + timeout;
        var frame = new DispatcherFrame();
        var check = new DispatcherTimer(DispatcherPriority.Background, _dispatcher) { Interval = TimeSpan.FromMilliseconds(50) };
        check.Tick += (_, _) =>
        {
            // The WM poll timer may be the one we're nested in (a drag started from a message): poll here too
            DrainMessages?.Invoke();
            if (done() || DateTime.UtcNow >= until)
            {
                check.Stop();
                frame.Continue = false;
            }
        };
        check.Start();
        try
        {
            Dispatcher.PushFrame(frame);
        }
        catch (InvalidOperationException ex)
        {
            Debug.WriteLine("RainwireFileDrops: can't wait here: " + ex.Message);
        }
        finally
        {
            check.Stop();
        }
    }

    /// <summary>A name that's safe as a file name in a folder ("download" if nothing is left).</summary>
    private static string SafeName(string name)
    {
        int cut = name.LastIndexOfAny(new[] { '/', '\\' });
        if (cut >= 0)
            name = name[(cut + 1)..];
        var bad = Path.GetInvalidFileNameChars();
        name = new string(name.Where(c => !bad.Contains(c) && c >= 0x20).ToArray()).Trim().TrimEnd('.');
        return name.Length == 0 ? "download" : name;
    }

    // ================================================================
    // Where the pointer is
    // ================================================================

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out RECT r);

    /// <summary>True when the pointer is outside the TERMinator window that holds el.</summary>
    public static bool PointerOutsideWindow(DependencyObject el)
    {
        if (Window.GetWindow(el) is not { } w || !GetCursorPos(out var p))
            return false;
        IntPtr hwnd = new WindowInteropHelper(w).Handle;
        if (hwnd == IntPtr.Zero || !GetWindowRect(hwnd, out var r))
            return false;
        return p.X < r.Left || p.Y < r.Top || p.X >= r.Right || p.Y >= r.Bottom;
    }
}

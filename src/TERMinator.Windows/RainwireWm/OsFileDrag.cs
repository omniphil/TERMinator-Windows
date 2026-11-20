using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

namespace TERMinator.Windows.RainwireWm;

/// <summary>
/// One file dragged out of TERMinator onto the OS (Explorer, the desktop, Outlook...) as a virtual file: an OLE data
/// object with CFSTR_FILEDESCRIPTORW + CFSTR_FILECONTENTS and IDataObjectAsyncCapability, so the file doesn't have
/// to exist when the drag starts. The bytes come from the board by ZMODEM only after the drop (DropOut, FileGet), so
/// the target asks for them late: Explorer, in async mode, from its own thread after the drop has returned.
///
/// Our COM object lives in the UI thread's apartment, so the target's GetData calls arrive on the UI thread. The
/// two waits (for the real name, for the bytes) are callbacks that pump a nested dispatcher frame
/// (RainwireFileDrops), so the WM poll, the ZMODEM auto-detect and the TransferDialog keep running meanwhile.
///
/// Run() calls ole32's DoDragDrop on the UI thread while the left button is down. A release over a target that
/// accepted the drag (last feedback effect not NONE) calls Dropped once, before the target's Drop runs.
/// </summary>
internal sealed class OsFileDrag
{
    // ---- COM interfaces (PreserveSig, so a missing format is a return code, not an exception) ----

    [ComImport, Guid("0000010E-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IDataObjectRaw
    {
        [PreserveSig] int GetData(ref FORMATETC format, out STGMEDIUM medium);
        [PreserveSig] int GetDataHere(ref FORMATETC format, ref STGMEDIUM medium);
        [PreserveSig] int QueryGetData(ref FORMATETC format);
        [PreserveSig] int GetCanonicalFormatEtc(ref FORMATETC formatIn, out FORMATETC formatOut);
        [PreserveSig] int SetData(ref FORMATETC format, ref STGMEDIUM medium, [MarshalAs(UnmanagedType.Bool)] bool release);
        [PreserveSig] int EnumFormatEtc(DATADIR direction, out IEnumFORMATETC? enumerator);
        [PreserveSig] int DAdvise(ref FORMATETC format, ADVF advf, IAdviseSink sink, out int connection);
        [PreserveSig] int DUnadvise(int connection);
        [PreserveSig] int EnumDAdvise(out IEnumSTATDATA? enumerator);
    }

    [ComImport, Guid("3D8B0590-F691-11d2-8EA9-006097DF5BD4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IDataObjectAsyncCapability
    {
        [PreserveSig] int SetAsyncMode(int doOpAsync);
        [PreserveSig] int GetAsyncMode(out int isOpAsync);
        [PreserveSig] int StartOperation(IntPtr bindCtx);
        [PreserveSig] int InOperation(out int inAsyncOp);
        [PreserveSig] int EndOperation(int result, IntPtr bindCtx, int effects);
    }

    [ComImport, Guid("00000121-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IDropSource
    {
        [PreserveSig] int QueryContinueDrag(int escapePressed, int keyState);
        [PreserveSig] int GiveFeedback(int effect);
    }

    [DllImport("ole32.dll")]
    private static extern int DoDragDrop(IDataObjectRaw data, IDropSource source, int okEffects, out int effect);

    [DllImport("ole32.dll")]
    private static extern void ReleaseStgMedium(ref STGMEDIUM medium);

    [DllImport("shell32.dll")]
    private static extern int SHCreateStdEnumFmtEtc(uint count, [In] FORMATETC[] formats, out IEnumFORMATETC enumerator);

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    private static extern int SHCreateStreamOnFileEx(string file, int mode, int attributes, [MarshalAs(UnmanagedType.Bool)] bool create,
        IntPtr template, out IntPtr stream);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClipboardFormat(string format);

    private const int S_OK = 0, S_FALSE = 1;
    private const int E_NOTIMPL = unchecked((int)0x80004001), E_FAIL = unchecked((int)0x80004005);
    private const int E_ABORT = unchecked((int)0x80004004);
    private const int DV_E_FORMATETC = unchecked((int)0x80040064), DV_E_TYMED = unchecked((int)0x80040069);
    private const int DV_E_LINDEX = unchecked((int)0x80040068);
    private const int OLE_E_ADVISENOTSUPPORTED = unchecked((int)0x80040003);
    private const int DATA_S_SAMEFORMATETC = 0x00040130;
    private const int DRAGDROP_S_DROP = 0x00040100, DRAGDROP_S_CANCEL = 0x00040101, DRAGDROP_S_USEDEFAULTCURSORS = 0x00040102;
    private const int MK_LBUTTON = 0x0001;
    private const int DROPEFFECT_NONE = 0, DROPEFFECT_COPY = 1;
    private const int STGM_READ = 0, STGM_SHARE_DENY_WRITE = 0x20;

    private static readonly short CfDescriptor = (short)RegisterClipboardFormat("FileGroupDescriptorW");
    private static readonly short CfContents = (short)RegisterClipboardFormat("FileContents");
    private static readonly short CfPreferredEffect = (short)RegisterClipboardFormat("Preferred DropEffect");

    /// <summary>The file's name and size (-1 unknown) as the target should see them. dropping: the drop is happening.</summary>
    public required Func<bool, (string Name, long Size)> Describe { get; init; }
    /// <summary>The finished file on disk, waiting for the transfer if need be; null when it failed.</summary>
    public required Func<string?> Contents { get; init; }
    /// <summary>Let go over a target that took it: send DropOut now.</summary>
    public required Action Dropped { get; init; }
    /// <summary>The target finished with the data (async EndOperation, or DoDragDrop returned without async).</summary>
    public Action? Finished { get; init; }

    private bool _dropped;

    /// <summary>Runs the OS drag (blocks in OLE's loop until the button is let go). True when it was dropped on a target.</summary>
    public bool Run()
    {
        var data = new DataObject(this);
        var source = new DropSource(this);
        int hr;
        int effect;
        try
        {
            hr = DoDragDrop(data, source, DROPEFFECT_COPY, out effect);
        }
        catch (Exception ex)
        {
            Debug.WriteLine("OsFileDrag: DoDragDrop failed: " + ex.Message);
            return false;
        }
        bool dropped = hr == DRAGDROP_S_DROP && _dropped;
        if (!data.InAsyncOperation)
            Finished?.Invoke();   // done with it now; an async target says so in EndOperation
        return dropped;
    }

    private sealed class DropSource(OsFileDrag owner) : IDropSource
    {
        private int _lastEffect;

        public int QueryContinueDrag(int escapePressed, int keyState)
        {
            if (escapePressed != 0)
                return DRAGDROP_S_CANCEL;
            if ((keyState & MK_LBUTTON) != 0)
                return S_OK;
            if (_lastEffect == DROPEFFECT_NONE)
                return DRAGDROP_S_CANCEL;   // let go over something that wouldn't take it
            if (!owner._dropped)
            {
                owner._dropped = true;
                owner.Dropped();
            }
            return DRAGDROP_S_DROP;
        }

        public int GiveFeedback(int effect)
        {
            _lastEffect = effect;
            return DRAGDROP_S_USEDEFAULTCURSORS;
        }
    }

    private sealed class DataObject(OsFileDrag owner) : IDataObjectRaw, IDataObjectAsyncCapability
    {
        private readonly Dictionary<short, byte[]> _stored = new();   // what the target set (shell drag formats)
        private bool _async = true;
        private bool _inOperation;
        private bool _finished;

        public bool InAsyncOperation => _inOperation;

        private bool Ours(short cf) => cf == CfDescriptor || cf == CfContents || cf == CfPreferredEffect;

        public int GetData(ref FORMATETC format, out STGMEDIUM medium)
        {
            medium = default;
            try
            {
                if ((format.dwAspect & DVASPECT.DVASPECT_CONTENT) == 0)
                    return DV_E_FORMATETC;
                if (format.cfFormat == CfDescriptor)
                {
                    if ((format.tymed & TYMED.TYMED_HGLOBAL) == 0)
                        return DV_E_TYMED;
                    var (name, size) = owner.Describe(owner._dropped);
                    if (name.Length == 0)
                        return E_FAIL;
                    medium = Global(Descriptor(name, size));
                    return S_OK;
                }
                if (format.cfFormat == CfContents)
                {
                    if (format.lindex is not (0 or -1))
                        return DV_E_LINDEX;
                    if ((format.tymed & (TYMED.TYMED_ISTREAM | TYMED.TYMED_HGLOBAL)) == 0)
                        return DV_E_TYMED;
                    if (!owner._dropped)
                        return E_FAIL;   // only after a real drop: hovering never starts a download
                    string? path = owner.Contents();
                    if (path == null)
                        return E_ABORT;
                    if ((format.tymed & TYMED.TYMED_ISTREAM) != 0
                        && SHCreateStreamOnFileEx(path, STGM_READ | STGM_SHARE_DENY_WRITE, 0, false, IntPtr.Zero, out IntPtr stream) == S_OK)
                    {
                        medium = new STGMEDIUM { tymed = TYMED.TYMED_ISTREAM, unionmember = stream };
                        return S_OK;
                    }
                    if ((format.tymed & TYMED.TYMED_HGLOBAL) != 0 && new FileInfo(path).Length < 512L * 1024 * 1024)
                    {
                        medium = Global(File.ReadAllBytes(path));
                        return S_OK;
                    }
                    return E_FAIL;
                }
                if (format.cfFormat == CfPreferredEffect)
                {
                    if ((format.tymed & TYMED.TYMED_HGLOBAL) == 0)
                        return DV_E_TYMED;
                    medium = Global(BitConverter.GetBytes(DROPEFFECT_COPY));
                    return S_OK;
                }
                if (_stored.TryGetValue(format.cfFormat, out var bytes) && (format.tymed & TYMED.TYMED_HGLOBAL) != 0)
                {
                    medium = Global(bytes);
                    return S_OK;
                }
                return DV_E_FORMATETC;
            }
            catch (Exception ex)
            {
                Debug.WriteLine("OsFileDrag: GetData: " + ex.Message);
                medium = default;
                return E_FAIL;
            }
        }

        public int GetDataHere(ref FORMATETC format, ref STGMEDIUM medium) => E_NOTIMPL;

        public int QueryGetData(ref FORMATETC format)
        {
            if ((format.dwAspect & DVASPECT.DVASPECT_CONTENT) == 0)
                return DV_E_FORMATETC;
            if (format.cfFormat == CfContents)
                return (format.tymed & (TYMED.TYMED_ISTREAM | TYMED.TYMED_HGLOBAL)) != 0 ? S_OK : DV_E_TYMED;
            if (Ours(format.cfFormat) || _stored.ContainsKey(format.cfFormat))
                return (format.tymed & TYMED.TYMED_HGLOBAL) != 0 ? S_OK : DV_E_TYMED;
            return DV_E_FORMATETC;
        }

        public int GetCanonicalFormatEtc(ref FORMATETC formatIn, out FORMATETC formatOut)
        {
            formatOut = formatIn;
            formatOut.ptd = IntPtr.Zero;
            return DATA_S_SAMEFORMATETC;
        }

        public int SetData(ref FORMATETC format, ref STGMEDIUM medium, bool release)
        {
            // The shell stores its own drag state here (DropDescription, Performed DropEffect...) and reads it back
            if (medium.tymed != TYMED.TYMED_HGLOBAL || medium.unionmember == IntPtr.Zero || Ours(format.cfFormat))
                return E_NOTIMPL;
            try
            {
                int size = (int)GlobalSize(medium.unionmember);
                IntPtr p = GlobalLock(medium.unionmember);
                if (p == IntPtr.Zero)
                    return E_FAIL;
                var copy = new byte[size];
                Marshal.Copy(p, copy, 0, size);
                GlobalUnlock(medium.unionmember);
                _stored[format.cfFormat] = copy;
            }
            catch
            {
                return E_FAIL;
            }
            if (release)
                ReleaseStgMedium(ref medium);
            return S_OK;
        }

        public int EnumFormatEtc(DATADIR direction, out IEnumFORMATETC? enumerator)
        {
            enumerator = null;
            if (direction != DATADIR.DATADIR_GET)
                return E_NOTIMPL;
            var formats = new[]
            {
                new FORMATETC { cfFormat = CfDescriptor, dwAspect = DVASPECT.DVASPECT_CONTENT, lindex = -1, tymed = TYMED.TYMED_HGLOBAL },
                new FORMATETC { cfFormat = CfContents, dwAspect = DVASPECT.DVASPECT_CONTENT, lindex = -1, tymed = TYMED.TYMED_ISTREAM | TYMED.TYMED_HGLOBAL },
                new FORMATETC { cfFormat = CfPreferredEffect, dwAspect = DVASPECT.DVASPECT_CONTENT, lindex = -1, tymed = TYMED.TYMED_HGLOBAL },
            };
            int hr = SHCreateStdEnumFmtEtc((uint)formats.Length, formats, out var e);
            enumerator = hr == S_OK ? e : null;
            return hr;
        }

        public int DAdvise(ref FORMATETC format, ADVF advf, IAdviseSink sink, out int connection)
        {
            connection = 0;
            return OLE_E_ADVISENOTSUPPORTED;
        }

        public int DUnadvise(int connection) => OLE_E_ADVISENOTSUPPORTED;

        public int EnumDAdvise(out IEnumSTATDATA? enumerator)
        {
            enumerator = null;
            return OLE_E_ADVISENOTSUPPORTED;
        }

        // ---- IDataObjectAsyncCapability: Explorer pulls the bytes on its own thread after the drop ----

        public int SetAsyncMode(int doOpAsync)
        {
            _async = doOpAsync != 0;
            return S_OK;
        }

        public int GetAsyncMode(out int isOpAsync)
        {
            isOpAsync = _async ? 1 : 0;
            return S_OK;
        }

        public int StartOperation(IntPtr bindCtx)
        {
            _inOperation = true;
            return S_OK;
        }

        public int InOperation(out int inAsyncOp)
        {
            inAsyncOp = _inOperation ? 1 : 0;
            return S_OK;
        }

        public int EndOperation(int result, IntPtr bindCtx, int effects)
        {
            _inOperation = false;
            if (!_finished)
            {
                _finished = true;
                owner.Finished?.Invoke();
            }
            return S_OK;
        }
    }

    // ---- HGLOBAL helpers ----

    [DllImport("kernel32.dll")] private static extern IntPtr GlobalAlloc(int flags, UIntPtr bytes);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalLock(IntPtr mem);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(IntPtr mem);
    [DllImport("kernel32.dll")] private static extern UIntPtr GlobalSize(IntPtr mem);

    private static STGMEDIUM Global(byte[] bytes)
    {
        IntPtr h = GlobalAlloc(0x0042 /* GHND: moveable, zeroed */, (UIntPtr)Math.Max(1, bytes.Length));
        if (h == IntPtr.Zero)
            throw new OutOfMemoryException();
        IntPtr p = GlobalLock(h);
        Marshal.Copy(bytes, 0, p, bytes.Length);
        GlobalUnlock(h);
        return new STGMEDIUM { tymed = TYMED.TYMED_HGLOBAL, unionmember = h };
    }

    /// <summary>A FILEGROUPDESCRIPTORW holding one FILEDESCRIPTORW (592 bytes): name, and size when known.</summary>
    private static byte[] Descriptor(string name, long size)
    {
        const int FD_ATTRIBUTES = 0x4, FD_WRITESTIME = 0x20, FD_FILESIZE = 0x40, FD_PROGRESSUI = 0x4000;
        const uint FD_UNICODE = 0x80000000;
        var b = new byte[4 + 592];
        BitConverter.GetBytes(1).CopyTo(b, 0);   // cItems
        int d = 4;
        uint flags = FD_ATTRIBUTES | FD_WRITESTIME | FD_PROGRESSUI | FD_UNICODE;
        if (size >= 0)
            flags |= FD_FILESIZE;
        BitConverter.GetBytes(flags).CopyTo(b, d + 0);
        BitConverter.GetBytes(0x80 /* FILE_ATTRIBUTE_NORMAL */).CopyTo(b, d + 36);
        BitConverter.GetBytes(DateTime.Now.ToFileTime()).CopyTo(b, d + 56);   // ftLastWriteTime
        if (size >= 0)
        {
            BitConverter.GetBytes((uint)(size >> 32)).CopyTo(b, d + 64);
            BitConverter.GetBytes((uint)(size & 0xFFFFFFFF)).CopyTo(b, d + 68);
        }
        var chars = Encoding.Unicode.GetBytes(name.Length > 259 ? name[..259] : name);
        chars.CopyTo(b, d + 72);
        return b;
    }
}

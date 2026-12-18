using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using SerialMonitor.Ssh;
using SerialMonitor.WinUI.Infrastructure;

namespace SerialMonitor.WinUI;

internal enum SftpDropResult { Cancelled, NotCopied, DownloadFailed, HandedOff, MoveRequested }

// FileGroupDescriptorW is cheap to inspect as often as a drop target likes.
// Even a target probing FileContents cannot start SFTP while the button is down.
[ComVisible(true), ClassInterface(ClassInterfaceType.None)]
internal sealed class SftpFileDrag : IDataObject, IDropSource, IAsyncDisposable
{
    private const int InvalidFormat = unchecked((int)0x80040064);
    private const int Drop = 0x40100, Cancel = 0x40101, DefaultCursors = 0x40102;
    private static readonly FORMATETC Descriptor = Format("FileGroupDescriptorW", TYMED.TYMED_HGLOBAL, -1);
    private static readonly FORMATETC Contents = Format("FileContents", TYMED.TYMED_ISTREAM, 0);
    private readonly RemoteEntry _entry;
    private readonly RemoteEntry[]? _batch;
    private static readonly FORMATETC FileDrop = new()
    {
        cfFormat = 15, dwAspect = DVASPECT.DVASPECT_CONTENT, lindex = -1, tymed = TYMED.TYMED_HGLOBAL
    };
    private readonly Lock _gate = new();
    private readonly Lazy<Task<DragDownload>> _download;
    private volatile bool _released;
    private volatile bool _requested, _supplied, _cancelled;
    private CancellationToken _cancel;

    internal SftpFileDrag(RemoteEntry entry, Func<Task<DragDownload>> download)
    {
        if (!entry.File || !SftpService.IsLocalName(entry.Name) || entry.Length < 0)
            throw new ArgumentException("Invalid Windows file name or type.");
        _entry = entry;
        _download = new(download);
    }

    internal SftpFileDrag(RemoteEntry[] entries, Func<Task<DragDownload>> download)
    {
        if (entries.Length == 0 || entries.Any(e => (!e.Directory && !e.File) || !SftpService.IsLocalName(e.Name)))
            throw new ArgumentException("Invalid Windows file name or type.");
        _entry = entries[0];
        if (entries.Length > 1 || _entry.Directory) _batch = entries;
        _download = new(download);
    }

    // The WinUI target and the shell STA must agree on exactly one consumer.
    // A remote drop claims the gesture without ever creating a local copy.
    private volatile bool _move;
    internal bool TryAcceptMove()
    {
        lock (_gate)
        {
            if (!_released || _cancelled || _requested || _move || _cancel.IsCancellationRequested) return false;
            _move = true;
            return true;
        }
    }

    internal SftpDropResult Result(bool accepted)
    {
        if (_requested && (!_download.IsValueCreated || !_download.Value.IsCompletedSuccessfully))
            return SftpDropResult.DownloadFailed;
        if (_cancelled || _cancel.IsCancellationRequested) return SftpDropResult.Cancelled;
        if (accepted && _move) return SftpDropResult.MoveRequested;
        return accepted && _supplied ? SftpDropResult.HandedOff : SftpDropResult.NotCopied;
    }

    internal Task<SftpDropResult> StartAsync(ShellDragImage? preview, CancellationToken cancel)
    {
        // WinUI owns its input queue. Run the modal OLE loop and synchronous
        // IDataObject requests on their own STA, including for slow servers.
        _cancel = cancel;
        var finished = new TaskCompletionSource<SftpDropResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { finished.TrySetResult(Start(preview)); }
            catch (Exception ex) { finished.TrySetException(ex); }
        }) { IsBackground = true, Name = "SFTP drag" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return finished.Task;
    }

    private SftpDropResult Start(ShellDragImage? preview)
    {
        Marshal.ThrowExceptionForHR(OleInitialize(0));
        try
        {
            // Let the shell store private formats (drag image, drop effects) and
            // negotiate background extraction with Explorer.
            SHCreateDataObject(0, 0, 0, this, typeof(IDataObject).GUID, out var data);
            try
            {
                var asyncCopy = (IDataObjectAsyncCapability)data;
                asyncCopy.SetAsyncMode(true);
                preview?.Attach(data);
                using var pointer = new ShellDragPointer();
                if (!pointer.Start(_cancel)) return Result(false);
                var result = DoDragDrop(data, this, 1 /* COPY */, out var effect);
                Marshal.ThrowExceptionForHR(result);
                if (result != Drop || (effect & 1) == 0) return Result(false);
                // Some targets return from Drop before requesting the stream.
                // Keep the STA servicing COM calls until extraction finishes.
                if (_released && !WaitForExtraction(asyncCopy.InOperation, _cancel.WaitHandle.WaitOne))
                    return Result(false);
                return Result(true);
            }
            finally
            {
                _released = false;
                Marshal.ReleaseComObject(data);
            }
        }
        finally { OleUninitialize(); }
    }

    internal static bool WaitForExtraction(Func<bool> inOperation, Func<int, bool> waitForCancellation)
    {
        while (inOperation())
            if (waitForCancellation(100)) return false;
        return true;
    }

    public async ValueTask DisposeAsync()
    {
        // A target can stop extraction while another call is waiting for
        // verification. Close admission before taking ownership of its result.
        Task<DragDownload> pending;
        lock (_gate)
        {
            _released = false;
            if (!_download.IsValueCreated) return;
            pending = _download.Value;
        }
        DragDownload copy;
        try { copy = await pending.ConfigureAwait(false); }
        catch when (pending.IsCanceled || pending.IsFaulted) { return; } // Already reported by the transfer.
        if (!await copy.ReleaseAsync().ConfigureAwait(false))
            RuntimeDiagnostics.RecordError("SFTP.DragCleanup", new IOException("Temporary drag file is still in use."));
    }

    public int QueryContinueDrag(bool escape, uint buttons)
    {
        if (escape || (buttons & 2) != 0 || _cancel.IsCancellationRequested)
        {
            _cancelled = true;
            return Cancel;
        }
        if ((buttons & 1) != 0) return 0;
        _released = true;
        return Drop;
    }

    public int GiveFeedback(uint effect) => DefaultCursors;

    private static FORMATETC Format(string name, TYMED type, int index) => new()
    {
        cfFormat = (short)RegisterClipboardFormat(name), dwAspect = DVASPECT.DVASPECT_CONTENT,
        lindex = index, tymed = type
    };

    // WinUI's data broker starts extracting on a positive readiness probe,
    // even while crossing our own window. Explorer can still enumerate the
    // formats and read the descriptor directly to show the copy cursor.
    public int QueryGetData(ref FORMATETC format) =>
        _released || _batch is not null ? CheckFormat(format) : InvalidFormat;

    private int CheckFormat(in FORMATETC format)
    {
        if (format.dwAspect != DVASPECT.DVASPECT_CONTENT) return InvalidFormat;
        if (_batch is not null)
            return format.cfFormat == FileDrop.cfFormat && format.lindex == -1 && format.tymed.HasFlag(FileDrop.tymed)
                ? 0 : InvalidFormat;
        if (format.cfFormat == Descriptor.cfFormat && format.lindex == -1 && format.tymed.HasFlag(Descriptor.tymed)) return 0;
        if (format.cfFormat == Contents.cfFormat && format.lindex is 0 or -1 && format.tymed.HasFlag(Contents.tymed)) return 0;
        return InvalidFormat;
    }

    public void GetData(ref FORMATETC format, out STGMEDIUM medium)
    {
        if (CheckFormat(format) != 0) throw new COMException(null, InvalidFormat);
        if (format.cfFormat == Descriptor.cfFormat)
        {
            medium = new() { tymed = Descriptor.tymed, unionmember = Describe() };
            return;
        }

        // Publish the shared task before the STA waits. COM can re-enter GetData
        // while waiting, and each reader needs its own seek position.
        Task<DragDownload> pending;
        lock (_gate)
        {
            if (!_released || _move || _cancel.IsCancellationRequested || (_batch is null && format.lindex != 0)) throw new COMException(null, InvalidFormat);
            _requested = true;
            pending = _download.Value;
        }
        var copy = pending.GetAwaiter().GetResult();
        if (!_released || _cancel.IsCancellationRequested) throw new COMException(null, InvalidFormat);
        if (_batch is not null)
        {
            medium = new() { tymed = FileDrop.tymed, unionmember = Paths(copy.Folder, _batch) };
            _supplied = true;
            return;
        }
        SHCreateStreamOnFileEx(copy.FilePath, 0x20 /* READ | SHARE_DENY_WRITE */, 0, false, 0, out var stream);
        medium = new() { tymed = Contents.tymed, unionmember = stream };
        _supplied = true;
    }

    // DROPFILES, followed by a double-NUL-terminated UTF-16 path list.
    // Materialize the hierarchy only after release, on the drag STA.
    private static nint Paths(string directory, RemoteEntry[] entries)
    {
        const int header = 20;
        var names = string.Join('\0', entries.Select(e => Path.Combine(directory, e.Name))) + "\0\0";
        var bytes = System.Text.Encoding.Unicode.GetBytes(names);
        var handle = GlobalAlloc(0x42, header + bytes.Length);
        if (handle == 0) throw new OutOfMemoryException();
        try
        {
            var pointer = GlobalLock(handle);
            if (pointer == 0) throw new OutOfMemoryException();
            try
            {
                Marshal.WriteInt32(pointer, header);
                Marshal.WriteInt32(pointer, 16, 1);
                Marshal.Copy(bytes, 0, pointer + header, bytes.Length);
            }
            finally { GlobalUnlock(handle); }
            return handle;
        }
        catch { GlobalFree(handle); throw; }
    }

    private nint Describe()
    {
        var file = new FileGroup
        {
            Count = 1,
            Flags = 0x4 | 0x40 | 0x4000, // FD_ATTRIBUTES | FD_FILESIZE | FD_PROGRESSUI
            Attributes = 0x80, // FILE_ATTRIBUTE_NORMAL
            SizeHigh = (uint)(_entry.Length >> 32),
            SizeLow = (uint)_entry.Length,
            Name = _entry.Name
        };
        var handle = GlobalAlloc(0x42 /* MOVEABLE | ZEROINIT */, Marshal.SizeOf<FileGroup>());
        if (handle == 0) throw new OutOfMemoryException();
        try
        {
            var pointer = GlobalLock(handle);
            if (pointer == 0) throw new OutOfMemoryException();
            try { Marshal.StructureToPtr(file, pointer, false); }
            finally { GlobalUnlock(handle); }
            return handle;
        }
        catch { GlobalFree(handle); throw; }
    }

    // FILEGROUPDESCRIPTORW with exactly one FILEDESCRIPTORW.
    [StructLayout(LayoutKind.Sequential, Pack = 4, CharSet = CharSet.Unicode)]
    private struct FileGroup
    {
        public uint Count, Flags;
        public Guid ClassId;
        public int Width, Height, X, Y;
        public uint Attributes;
        public FILETIME Created, Accessed, Modified;
        public uint SizeHigh, SizeLow;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Name;
    }

    public IEnumFORMATETC EnumFormatEtc(DATADIR direction)
    {
        if (direction != DATADIR.DATADIR_GET) throw new NotImplementedException();
        FORMATETC[] supported = _batch is null ? [Descriptor, Contents] : [FileDrop];
        SHCreateStdEnumFmtEtc((uint)supported.Length, supported, out var formats);
        return formats;
    }

    public void GetDataHere(ref FORMATETC format, ref STGMEDIUM medium) => throw new NotImplementedException();
    public void SetData(ref FORMATETC format, ref STGMEDIUM medium, bool release) => throw new NotImplementedException();
    public int GetCanonicalFormatEtc(ref FORMATETC input, out FORMATETC output) { output = default; return 0x40130; }
    public int DAdvise(ref FORMATETC format, ADVF flags, IAdviseSink sink, out int connection) =>
        throw new NotImplementedException();
    public void DUnadvise(int connection) => throw new NotImplementedException();
    public int EnumDAdvise(out IEnumSTATDATA? data) => throw new NotImplementedException();

    [DllImport("ole32.dll")] private static extern int OleInitialize(nint reserved);
    [DllImport("ole32.dll")] private static extern void OleUninitialize();
    [DllImport("ole32.dll")] private static extern int DoDragDrop(IDataObject data, IDropSource source, uint allowed, out uint effect);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterClipboardFormat(string name);
    [DllImport("kernel32.dll")] private static extern nint GlobalAlloc(uint flags, nint size);
    [DllImport("kernel32.dll")] private static extern nint GlobalLock(nint handle);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(nint handle);
    [DllImport("kernel32.dll")] private static extern nint GlobalFree(nint handle);
    [DllImport("shell32.dll", PreserveSig = false)]
    private static extern void SHCreateDataObject(nint parent, uint count, nint children, IDataObject inner,
        in Guid iid, out IDataObject data);
    [DllImport("shell32.dll", PreserveSig = false)]
    private static extern void SHCreateStdEnumFmtEtc(uint count, FORMATETC[] formats, out IEnumFORMATETC result);
    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true, PreserveSig = false)]
    private static extern void SHCreateStreamOnFileEx(string path, uint mode, uint attributes, bool create, nint template, out nint stream);
}

[ComVisible(true), Guid("00000121-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IDropSource
{
    [PreserveSig] int QueryContinueDrag(bool escape, uint buttons);
    [PreserveSig] int GiveFeedback(uint effect);
}

[ComImport, Guid("3D8B0590-F691-11D2-8EA9-006097DF5BD4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IDataObjectAsyncCapability
{
    void SetAsyncMode(bool enabled);
    bool GetAsyncMode();
    void StartOperation(nint context);
    bool InOperation();
}

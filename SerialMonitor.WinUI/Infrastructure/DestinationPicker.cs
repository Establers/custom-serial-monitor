using System.Runtime.InteropServices;
using System.Text;

namespace SerialMonitor.WinUI.Infrastructure;

// Select a destination without creating it. The WinRT save picker creates an
// empty StorageFile before export, leaving a misleading file behind on Cancel.
internal static partial class DestinationPicker
{
    private const int Canceled = unchecked((int)0x800704C7);
    private const uint OverwritePrompt = 0x2;
    private const uint NoChangeDirectory = 0x8;
    private const uint PickFolders = 0x20;
    private const uint ForceFileSystem = 0x40;
    private const uint PathMustExist = 0x800;
    private const uint DoNotTestFileCreation = 0x10000;
    private const uint FileSystemPath = 0x80058000;
    private static readonly Guid SaveDialogClass = new("C0B4E2F3-BA21-4773-8DBA-335EC946EB8B");
    private static readonly Guid OpenDialogClass = new("DC1C5A9C-E88A-4DDE-A5A1-60F82A20AEF7");
    private static readonly Guid PickerSettings = new("839E85B8-AB36-4DFC-B6B5-A5BF53E8E073");
    private static readonly Guid FolderSettings = new("891853AB-8A1A-499A-9BB5-3606DCE51F67");

    public static Task<string?> PickLogAsync(nint owner, string suggestedName, string title, string fileType, string commitText) =>
        PickAsync(owner, SaveDialogClass, PickerSettings, title, commitText, OverwritePrompt | DoNotTestFileCreation,
            dialog =>
            {
                dialog.SetFileTypes(1, [new FilterSpec { Name = fileType, Pattern = "*.log;*.txt" }]);
                dialog.SetDefaultExtension("log");
                dialog.SetFileName(suggestedName);
            }, path => path);

    internal sealed record Folder(string Parent, string Name)
    {
        internal static Folder FromPath(string path)
        {
            var target = Path.TrimEndingDirectorySeparator(path);
            var parent = Path.GetDirectoryName(target) ?? target;
            return new(Path.GetFullPath(parent), Path.GetFileName(target));
        }
    }

    public static Task<Folder?> PickFolderAsync(nint owner, string suggestedName, string title, string locationLabel,
        string commitText)
    {
        var events = new FolderEvents(suggestedName);
        return PickAsync(owner, OpenDialogClass, FolderSettings, title, commitText, PickFolders, dialog =>
        {
            dialog.SetFileNameLabel(locationLabel);
            dialog.SetFileName(suggestedName);
        }, events.Selection, events);
    }

    private static Task<T?> PickAsync<T>(nint owner, Guid dialogClass, Guid settings, string title, string commitText,
        uint flags, Action<IFileDialog> configure, Func<string, T> select, IFileDialogEvents? events = null) where T : class
    {
        var completion = new TaskCompletionSource<T?>(TaskCreationOptions.RunContinuationsAsynchronously);
        // The native dialog owns an STA/message loop; the WinUI dispatcher remains
        // free to render RX and process background-service notifications.
        var thread = new Thread(() =>
        {
            try { completion.TrySetResult(Show()); }
            catch (Exception ex) { completion.TrySetException(ex); }
        }) { IsBackground = true, Name = "Destination picker" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;

        T? Show()
        {
            var dialog = (IFileDialog)Activator.CreateInstance(Type.GetTypeFromCLSID(dialogClass, throwOnError: true)!)!;
            IShellItem? item = null;
            try
            {
                dialog.SetClientGuid(ref settings);
                dialog.GetOptions(out var options);
                dialog.SetOptions(options | flags | NoChangeDirectory | ForceFileSystem | PathMustExist);
                configure(dialog);
                dialog.SetTitle(title);
                dialog.SetOkButtonLabel(commitText);
                uint cookie = 0;
                if (events is not null) dialog.Advise(events, out cookie);
                int result;
                try { result = dialog.Show(owner); }
                finally { if (events is not null) dialog.Unadvise(cookie); }
                if (result == Canceled) return null;
                Marshal.ThrowExceptionForHR(result);
                dialog.GetResult(out item);
                item.GetDisplayName(FileSystemPath, out var path);
                return select(path);
            }
            finally
            {
                if (item is not null) Marshal.ReleaseComObject(item);
                Marshal.ReleaseComObject(dialog);
            }
        }
    }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    private sealed class FolderEvents(string suggestedName) : IFileDialogEvents
    {
        private const uint WmCommand = 0x0111, WmNcDestroy = 0x0082, EmGetModify = 0x00b8;
        private const int IdOk = 1, FolderEdit = 0x0480; // edt1 in the Windows common dialog
        private const int EnKillFocus = 0x0200, EnChange = 0x0300, EnUpdate = 0x0400;
        private IFileDialog? _dialog;
        private SubclassProc? _procedure;
        private nint _edit;
        private bool _restoring, _navigating;
        private string _name = suggestedName;
        private Folder? _pending;

        internal Folder Selection(string path) =>
            _pending is { } folder && string.Equals(folder.Parent, path, StringComparison.OrdinalIgnoreCase)
                ? new(path, folder.Name) : Folder.FromPath(path);

        // GetFileName can return the highlighted row even when the edit box
        // shows the user's folder name. Confirm exactly what is visible.
        private string DestinationText(IFileDialog dialog)
        {
            if (_edit == 0)
            {
                dialog.GetFileName(out var text);
                return text;
            }
            var buffer = new StringBuilder(GetWindowTextLength(_edit) + 1);
            GetWindowText(_edit, buffer, buffer.Capacity);
            return buffer.ToString();
        }

        private void RememberName(IFileDialog dialog)
        {
            var text = DestinationText(dialog);
            if (!Path.IsPathRooted(text)) _name = text;
        }

        public void OnFolderChanging(IFileDialog dialog, IShellItem next)
        {
            if (_dialog is null) return;
            if (_edit != 0) RememberName(dialog);
            _navigating = true;
        }

        public void OnFolderChange(IFileDialog dialog)
        {
            _pending = null;
            if (_dialog is null)
            {
                ((IOleWindow)dialog).GetWindow(out var window);
                _procedure = OnMessage;
                if (!SetWindowSubclass(window, _procedure, 1, 0)) return;
                _edit = GetDlgItem(window, FolderEdit);
                _dialog = dialog;
                return;
            }

            // The folder picker replaces the text with the folder just entered
            // and caches the old suggestion. Reset both when navigating.
            try
            {
                dialog.SetFileName("");
                dialog.SetFileName(_name);
            }
            finally { _navigating = false; }
        }

        private static bool HasSelection(IFileDialog dialog)
        {
            if (dialog.GetCurrentSelection(out var row) < 0 || row == 0) return false;
            Marshal.Release(row);
            return true;
        }

        public void OnSelectionChange(IFileDialog dialog)
        {
            // Back/Up can reselect a child *after* OnFolderChange. Restoring
            // through SetFileName here would also clear the list selection,
            // preventing double-click and keyboard navigation.
            if (_edit == 0 || _restoring || _navigating || _pending is not null ||
                !HasSelection(dialog) || DestinationText(dialog) == _name) return;
            _restoring = true;
            try { SetWindowText(_edit, _name); }
            finally { _restoring = false; }
        }

        private nint OnMessage(nint window, uint message, nuint wParam, nint lParam, nuint id, nuint data)
        {
            if (message == WmNcDestroy)
                RemoveWindowSubclass(window, _procedure!, id);
            else if (message == WmCommand && _edit != 0 && lParam == _edit)
            {
                var notification = wParam >> 16;
                // Only suppress notifications from our synchronous restoration.
                if (_restoring && notification is EnChange or EnUpdate) return 0;
                if (!_navigating && notification is EnChange or EnKillFocus)
                {
                    // A double-click can replace the field before it loses focus.
                    // Remember typing, but ignore updates from the selected row.
                    try
                    {
                        // A typed name that matches an existing folder also
                        // counts as a shell selection. Keep the user's last edit.
                        if (notification == EnKillFocus || SendMessage(_edit, EmGetModify, 0, 0) != 0 ||
                            !HasSelection(_dialog!)) RememberName(_dialog!);
                    }
                    catch (Exception) { /* Keep the last known name across a native callback failure. */ }
                }
            }
            else if (message == WmCommand && wParam == IdOk)
            {
                // FOS_PICKFOLDERS rejects a new child before OnFileOk. Have the
                // shell validate its existing parent, then create the child only
                // after the picker succeeds and the SSH selection is still current.
                _pending = null;
                try
                {
                    var dialog = _dialog!;
                    var text = DestinationText(dialog);
                    var absolute = Path.IsPathFullyQualified(text);
                    var target = absolute ? Folder.FromPath(text) : new Folder(CurrentPath(dialog), text);
                    // Leave a bad path intact for the shell's error prompt. Otherwise
                    // a retry could use the missing parent's name as the destination.
                    if (!absolute || Directory.Exists(target.Parent))
                    {
                        // Enter in the edit box would navigate instead of accepting.
                        if (lParam != 0) SetFocus(lParam);
                        dialog.SetFileName(target.Parent);
                        _pending = target;
                    }
                }
                catch (Exception)
                {
                    // Never propagate an exception across the window procedure.
                    // The shell handles locations without a filesystem path.
                }
            }
            return DefSubclassProc(window, message, wParam, lParam);
        }

        private static string CurrentPath(IFileDialog dialog)
        {
            dialog.GetFolder(out var item);
            try { item.GetDisplayName(FileSystemPath, out var path); return path; }
            finally { Marshal.ReleaseComObject(item); }
        }

        public void OnFileOk(IFileDialog dialog) { }
        public void OnShareViolation(IFileDialog dialog, nint item, out uint response) => response = 0;
        public void OnTypeChange(IFileDialog dialog) { }
        public void OnOverwrite(IFileDialog dialog, nint item, out uint response) => response = 0;
    }

    [ComVisible(true), Guid("973510DB-7D7F-452B-8975-74A85828D354"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileDialogEvents
    {
        void OnFileOk(IFileDialog dialog);
        void OnFolderChanging(IFileDialog dialog, IShellItem folder);
        void OnFolderChange(IFileDialog dialog);
        void OnSelectionChange(IFileDialog dialog);
        void OnShareViolation(IFileDialog dialog, nint item, out uint response);
        void OnTypeChange(IFileDialog dialog);
        void OnOverwrite(IFileDialog dialog, nint item, out uint response);
    }

    private delegate nint SubclassProc(nint hwnd, uint message, nuint wParam, nint lParam, nuint id, nuint data);
    [DllImport("user32.dll")]
    private static extern nint SetFocus(nint window);
    [DllImport("user32.dll")]
    private static extern nint GetDlgItem(nint window, int id);
    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendMessage(nint window, uint message, nint wParam, nint lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLength(nint window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(nint window, StringBuilder text, int size);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool SetWindowText(nint window, string text);
    [DllImport("comctl32.dll")]
    private static extern bool SetWindowSubclass(nint hwnd, SubclassProc callback, nuint id, nuint data);
    [DllImport("comctl32.dll")]
    private static extern bool RemoveWindowSubclass(nint hwnd, SubclassProc callback, nuint id);
    [DllImport("comctl32.dll")]
    private static extern nint DefSubclassProc(nint hwnd, uint message, nuint wParam, nint lParam);

    [ComImport, Guid("00000114-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IOleWindow
    {
        void GetWindow(out nint window);
        void ContextSensitiveHelp(bool enter);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct FilterSpec
    {
        [MarshalAs(UnmanagedType.LPWStr)] public string Name;
        [MarshalAs(UnmanagedType.LPWStr)] public string Pattern;
    }

    // Declaration order follows IModalWindow/IFileDialog in Windows SDK
    // ShObjIdl_core.h. Unused methods retain their slots in the native vtable.
    [ComImport, Guid("42F85136-DB7E-439C-85F1-E4075D135FC8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileDialog
    {
        [PreserveSig] int Show(nint owner);
        void SetFileTypes(uint count, [In, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] FilterSpec[] filters);
        void SetFileTypeIndex(uint index);
        void GetFileTypeIndex(out uint index);
        void Advise(IFileDialogEvents events, out uint cookie);
        void Unadvise(uint cookie);
        void SetOptions(uint options);
        void GetOptions(out uint options);
        void SetDefaultFolder(nint item);
        void SetFolder(nint item);
        void GetFolder(out IShellItem item);
        [PreserveSig] int GetCurrentSelection(out nint item);
        void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string name);
        void GetFileName([MarshalAs(UnmanagedType.LPWStr)] out string name);
        void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string title);
        void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string text);
        void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string text);
        void GetResult(out IShellItem item);
        void AddPlace(nint item, uint location);
        void SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string extension);
        void Close(int result);
        void SetClientGuid(ref Guid guid);
        void ClearClientData();
        void SetFilter(nint filter);
    }

    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        void BindToHandler(nint context, ref Guid handler, ref Guid iid, out nint result);
        void GetParent(out nint parent);
        void GetDisplayName(uint format, [MarshalAs(UnmanagedType.LPWStr)] out string name);
        void GetAttributes(uint mask, out uint attributes);
        void Compare(nint item, uint hint, out int order);
    }
}

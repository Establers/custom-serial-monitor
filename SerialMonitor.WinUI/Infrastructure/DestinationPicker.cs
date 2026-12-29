using System.Runtime.InteropServices;

namespace SerialMonitor.WinUI.Infrastructure;

// Select a destination without creating it. The WinRT save picker creates an
// empty StorageFile before export, leaving a misleading file behind on Cancel.
internal static class DestinationPicker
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

    internal sealed record Folder(string Parent, string Name);

    public static Task<Folder?> PickFolderAsync(nint owner, string suggestedName, string title, string locationLabel,
        string nameLabel, string commitText)
    {
        // The standard folder field selects an existing parent. Keep the new
        // child name editable and intact while navigating between parents.
        var events = new FolderEvents();
        return PickAsync(owner, OpenDialogClass, FolderSettings, title, commitText, PickFolders, dialog =>
        {
            dialog.SetFileNameLabel(locationLabel);
            var controls = (IFileDialogCustomize)dialog;
            controls.AddText(1, nameLabel);
            controls.AddEditBox(FolderEvents.NameId, suggestedName);
        }, path => new Folder(path, events.Name), events);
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

    // Windows destroys custom edit controls before Show returns. Read the
    // current value during confirmation, while the edit box is still live.
    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    private sealed class FolderEvents : IFileDialogEvents
    {
        internal const uint NameId = 2;
        internal string Name { get; private set; } = "";

        public void OnFileOk(IFileDialog dialog)
        {
            ((IFileDialogCustomize)dialog).GetEditBoxText(NameId, out var name);
            Name = name;
        }

        public void OnFolderChanging(IFileDialog dialog, nint folder) { }
        public void OnFolderChange(IFileDialog dialog) { }
        public void OnSelectionChange(IFileDialog dialog) { }
        public void OnShareViolation(IFileDialog dialog, nint item, out uint response) => response = 0;
        public void OnTypeChange(IFileDialog dialog) { }
        public void OnOverwrite(IFileDialog dialog, nint item, out uint response) => response = 0;
    }

    [ComVisible(true), Guid("973510DB-7D7F-452B-8975-74A85828D354"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileDialogEvents
    {
        void OnFileOk(IFileDialog dialog);
        void OnFolderChanging(IFileDialog dialog, nint folder);
        void OnFolderChange(IFileDialog dialog);
        void OnSelectionChange(IFileDialog dialog);
        void OnShareViolation(IFileDialog dialog, nint item, out uint response);
        void OnTypeChange(IFileDialog dialog);
        void OnOverwrite(IFileDialog dialog, nint item, out uint response);
    }

    [ComImport, Guid("E6FDD21A-163F-4975-9C8C-A69F1BA37034"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileDialogCustomize
    {
        void EnableOpenDropDown(uint id);
        void AddMenu(uint id, [MarshalAs(UnmanagedType.LPWStr)] string label);
        void AddPushButton(uint id, [MarshalAs(UnmanagedType.LPWStr)] string label);
        void AddComboBox(uint id);
        void AddRadioButtonList(uint id);
        void AddCheckButton(uint id, [MarshalAs(UnmanagedType.LPWStr)] string label, bool value);
        void AddEditBox(uint id, [MarshalAs(UnmanagedType.LPWStr)] string text);
        void AddSeparator(uint id);
        void AddText(uint id, [MarshalAs(UnmanagedType.LPWStr)] string text);
        void SetControlLabel(uint id, [MarshalAs(UnmanagedType.LPWStr)] string label);
        void GetControlState(uint id, out uint state);
        void SetControlState(uint id, uint state);
        void GetEditBoxText(uint id, [MarshalAs(UnmanagedType.LPWStr)] out string text);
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
        void GetFolder(out nint item);
        void GetCurrentSelection(out nint item);
        void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string name);
        void GetFileName(out nint name);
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

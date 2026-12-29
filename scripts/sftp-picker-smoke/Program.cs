using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;

namespace SerialMonitor.WinUI.Infrastructure;

// Run the real folder events with a private shell history and sample folders.
// All input targets this process's dialog. No SSH connection or desktop clicks.
internal static partial class DestinationPicker
{
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void SHCreateItemFromParsingName(string path, nint context, ref Guid iid, out nint item);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindow(string className, string caption);
    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    private static extern bool PostMessage(nint window, uint message, nint wParam, nint lParam);
    [DllImport("user32.dll")]
    private static extern bool ScreenToClient(nint window, ref System.Drawing.Point point);
    [DllImport("user32.dll")]
    private static extern nint GetAncestor(nint window, uint flags);

    private static async Task Main()
    {
        var root = Directory.CreateTempSubdirectory("SftpPicker-");
        try
        {
            root.CreateSubdirectory("backup/december");
            root.CreateSubdirectory("existing");
            await CheckNavigation(root.FullName, "device-logs");
            await CheckNavigation(root.FullName, "장비 기록");
            await CheckNavigation(root.FullName, "existing");
            Console.WriteLine("PASS: navigation and confirmed path with default, edited and existing folder names");
        }
        finally { root.Delete(true); }
    }

    private static async Task CheckNavigation(string root, string expected)
    {
        const string original = "device-logs";
        var title = $"SFTP picker {Guid.NewGuid():N}";
        var events = new FolderEvents(original);
        var pending = PickAsync(0, OpenDialogClass, Guid.NewGuid(), title, "Download", PickFolders, dialog =>
        {
            var iid = typeof(IShellItem).GUID;
            SHCreateItemFromParsingName(root, 0, ref iid, out var folder);
            try { dialog.SetFolder(folder); }
            finally { Marshal.Release(folder); }
            dialog.SetFileName(original);
        }, events.Selection, events);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        nint picker = 0, edit = 0;
        string Text()
        {
            var buffer = new StringBuilder(256);
            GetWindowText(edit, buffer, buffer.Capacity);
            return buffer.ToString();
        }
        async Task<AutomationElement> Row(string name)
        {
            var condition = new AndCondition(new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem),
                new PropertyCondition(AutomationElement.NameProperty, name));
            while (true)
            {
                await Task.Delay(50, timeout.Token);
                if (AutomationElement.FromHandle(picker).FindFirst(TreeScope.Descendants, condition) is { } row)
                    return row;
            }
        }
        async Task Open(string name)
        {
            var row = await Row(name);
            ((SelectionItemPattern)row.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
            ((InvokePattern)row.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
        }
        try
        {
            do
            {
                await Task.Delay(50, timeout.Token);
                picker = FindWindow("#32770", title);
                if (picker != 0) edit = GetDlgItem(picker, 0x0480);
            } while (edit == 0 || Text() != original);
            if (expected == "existing")
            {
                SendMessage(edit, 0x00b1, 0, -1); // EM_SETSEL
                foreach (var c in expected) SendMessage(edit, 0x0102, c, 1); // WM_CHAR
                if (Text() != expected) throw new IOException("Cannot type the existing name");
                // UI Automation Select moves focus first, hiding the case where
                // the row overwrites the text before the edit loses focus.
                var row = await Row("backup");
                var rect = row.Current.BoundingRectangle;
                while (row.Current.NativeWindowHandle == 0) row = TreeWalker.RawViewWalker.GetParent(row);
                var list = (nint)row.Current.NativeWindowHandle;
                var point = new System.Drawing.Point((int)rect.Left + 28, (int)(rect.Top + rect.Height / 2));
                if (GetAncestor(list, 2) != picker || !ScreenToClient(list, ref point))
                    throw new IOException("Cannot locate the test picker list");
                var at = (nint)((point.Y << 16) | point.X);
                PostMessage(list, 0x0200, 0, at); // WM_MOUSEMOVE
                PostMessage(list, 0x0201, 1, at); // WM_LBUTTONDOWN
                PostMessage(list, 0x0202, 0, at); // WM_LBUTTONUP
                await Task.Delay(60, timeout.Token);
                PostMessage(list, 0x0203, 1, at); // WM_LBUTTONDBLCLK
                PostMessage(list, 0x0202, 0, at);
            }
            else
            {
                if (expected != original && !SetWindowText(edit, expected)) throw new IOException("Cannot edit name");
                await Open("backup");
            }
            await Open("december");
            await Task.Delay(500, timeout.Token);
            if (Text() != expected) throw new IOException($"Opening a folder changed the name to {Text()}");
            PostMessage(picker, 0x0319, picker, 1 << 16); // WM_APPCOMMAND, browser Back
            await Row("december");
            await Task.Delay(200, timeout.Token);
            if (Text() != expected) throw new IOException($"Back changed the name to {Text()}");
            PostMessage(GetDlgItem(picker, 1), 0x00F5, 0, 0); // BM_CLICK
            var result = await pending.WaitAsync(timeout.Token);
            if (result != new Folder(Path.Combine(root, "backup"), expected))
                throw new IOException($"Unexpected destination: {result}");
        }
        finally { if (picker != 0 && !pending.IsCompleted) PostMessage(picker, 0x0010, 0, 0); }
    }
}

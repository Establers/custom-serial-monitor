using System.Diagnostics;
using System.Drawing;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Windows.Graphics.Imaging;

public static partial class StartupHook
{
    [DllImport("user32.dll")] private static extern nint GetLastActivePopup(nint owner);
    [DllImport("user32.dll")] private static extern nint GetDlgItem(nint dialog, int id);
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint window, out Rectangle rect);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(nint window, StringBuilder text, int size);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool SetWindowText(nint window, string text);

    // Exercise the shell picker only. No files are downloaded or created.
    private static async Task CheckSftpFolderPickerAsync(Assembly app)
    {
        var owner = Process.GetCurrentProcess().MainWindowHandle;
        var picker = app.GetType("SerialMonitor.WinUI.Infrastructure.DestinationPicker", true)!;
        const string example = "device-logs";
        foreach (var action in new[] { "cancel", "missing", "click", "enter" })
        {
            var pending = (Task)picker.GetMethod("PickFolderAsync")!.Invoke(null,
                [owner, example, "폴더 다운로드", "저장 위치", "다운로드"])!;
            nint dialog = 0, edit = 0;
            await Until(() =>
            {
                dialog = GetLastActivePopup(owner);
                if (dialog == 0 || dialog == owner) return false;
                GetWindowThreadProcessId(dialog, out var pid);
                if (pid != Environment.ProcessId) return false;
                edit = GetDlgItem(dialog, 0x0480); // edt1, the standard folder field
                var text = new StringBuilder(256);
                return edit != 0 && GetWindowText(edit, text, text.Capacity) > 0 && text.ToString() == example;
            }, $"Native destination field contains the selected folder ({action})");

            if (action == "cancel")
            {
                await Task.Delay(400);
                Check(GetClientRect(dialog, out var client), "Read the folder picker dimensions");
                Check(GetClientRect(edit, out var field) &&
                    field.Width > client.Width / 2, "Folder name uses the full-width destination field");
                var height = Math.Min(client.Height, field.Height * 4);
                var area = new Rectangle(0, client.Height - height, client.Width, height);
                await WritePixelsAsync("sftp-folder-picker.png", CaptureTerminalPixels(dialog, area),
                    area.Width, area.Height, BitmapAlphaMode.Ignore);
                Check(PostMessage(dialog, 0x0010, 0, 0), "Cancel the test picker");
            }
            else if (action == "missing")
            {
                var path = Path.Combine(Path.GetTempPath(), "missing-parent", example);
                var ok = GetDlgItem(dialog, 1);
                Check(!Directory.Exists(Path.GetDirectoryName(path)) && SetWindowText(edit, path) &&
                    ok != 0 && PostMessage(ok, 0x00f5, 0, 0), "Submit a missing parent folder");
                nint warning = 0;
                await Until(() =>
                {
                    warning = GetLastActivePopup(owner);
                    if (warning == 0 || warning == owner || warning == dialog) return false;
                    GetWindowThreadProcessId(warning, out var pid);
                    return pid == Environment.ProcessId;
                }, "The test picker warns about the missing folder");
                Check(PostMessage(warning, 0x0010, 0, 0), "Dismiss the picker warning");
                await Until(() => GetLastActivePopup(owner) == dialog, "Back in the picker");
                var text = new StringBuilder(path.Length + 1);
                GetWindowText(edit, text, text.Capacity);
                Check(text.ToString() == path, "A retry preserves the complete destination");
                Check(PostMessage(dialog, 0x0010, 0, 0), "Cancel after a rejected destination");
            }
            else if (action == "click")
            {
                var ok = GetDlgItem(dialog, 1);
                Check(ok != 0 && PostMessage(ok, 0x00f5, 0, 0), "Accept the original folder name");
            }
            else
            {
                Check(SetWindowText(edit, "장비 기록"), "Rename in the standard field");
                Check(PostMessage(edit, 0x0100, 13, 0x001c0001) &&
                    PostMessage(edit, 0x0101, 13, unchecked((int)0xc01c0001)), "Confirm the new name with Enter");
            }
            await pending.WaitAsync(TimeSpan.FromSeconds(5));
            var result = Get(pending, "Result");
            if (action is "cancel" or "missing") Check(result is null, "Cancelling returns no folder");
            else Check(result is not null && Directory.Exists((string)Get(result, "Parent")) &&
                (string)Get(result, "Name") == (action == "click" ? example : "장비 기록"),
                "The selected parent and the requested folder name are returned separately");
        }
    }
}

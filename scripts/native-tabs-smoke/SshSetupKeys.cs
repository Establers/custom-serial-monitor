using System.Runtime.InteropServices;

public static partial class StartupHook
{
    [DllImport("user32.dll")]
    private static extern nint GetFocus();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hwnd, out uint processId);

    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    private static extern bool PostMessage(nint hwnd, uint message, nuint key, nint flags);

    // Route only to the test app's own focused window, never to the desktop.
    private static void PostSetupKey(byte key, int scanCode)
    {
        var hwnd = GetFocus();
        GetWindowThreadProcessId(hwnd, out var pid);
        Check(hwnd != 0 && pid == Environment.ProcessId, "Keyboard target belongs to the test process");
        var down = 1 | (scanCode << 16);
        Check(PostMessage(hwnd, 0x100, key, down) && PostMessage(hwnd, 0x101, key, down | unchecked((int)0xc0000000)),
            "Queued key down and up");
    }

    private static async Task CheckSetupKeysAsync(object dialog, object method, object secret)
    {
        // Observe the real dialog result and veto closing so this test can never connect.
        string? result = null;
        void Closing(object sender, object args)
        {
            Set(args, "Cancel", true);
            result = Get(args, "Result").ToString();
        }
        var closing = dialog.GetType().GetEvent("Closing")!;
        Action<object, object> observe = Closing;
        closing.AddEventHandler(dialog, observe.Method.CreateDelegate(closing.EventHandlerType!, observe.Target));
        var focus = Enum.Parse(Xaml("FocusState"), "Programmatic");
        Call(method, "Focus", focus);
        Set(method, "IsDropDownOpen", true);
        await Task.Delay(300);
        PostSetupKey(13, 0x1c);
        await Until(() => !(bool)Get(method, "IsDropDownOpen"), "Enter selects a dropdown item");
        await Task.Delay(250);
        Check(result is null, "Picking an item does not submit or cancel the dialog");
        Call(secret, "Focus", focus);
        Set(secret, "Password", "demo!");
        await Task.Delay(200);
        PostSetupKey(13, 0x1c);
        await Until(() => result is not null, "Password field processes Enter");
        Check(result == "Primary", "Enter requests Connect");
        result = null;
        await Task.Delay(200);
        PostSetupKey(27, 1);
        await Until(() => result is not null, "Escape reaches the setup dialog");
        Check(result == "None", "Escape requests Cancel");
    }
}

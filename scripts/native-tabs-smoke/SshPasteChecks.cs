using System.Text.Json;
using Windows.Foundation;

public static partial class StartupHook
{
    // Drive the real WebView listener without reading or replacing the user's clipboard.
    private static async Task CheckSshPasteAsync(object tab, object serial, Func<string> input)
    {
        var web = Get(Get(Field(tab, "_terminal"), "View"), "CoreWebView2");
        async Task Paste(string text)
        {
            var script = $$"""
                (() => {
                  const clipboardData = new DataTransfer();
                  clipboardData.setData('text/plain', {{JsonSerializer.Serialize(text)}});
                  terminal.textarea.dispatchEvent(new ClipboardEvent('paste', {
                    clipboardData, bubbles: true, cancelable: true
                  }));
                })()
                """;
            await (IAsyncOperation<string>)Call(web, "ExecuteScriptAsync", script)!;
        }

        var expected = input();
        async Task Answer(bool accept)
        {
            await Until(() => (bool)Get(tab, "HasDialog"), "Confirm SSH paste");
            await Task.Delay(450);
            var dialog = Dialog(serial);
            Check(input() == expected && Get(dialog, "DefaultButton").ToString() == "Primary",
                "Multiline paste waits for confirmation with Paste as the default");
            if (accept)
            {
                await CaptureElementAsync(Named(dialog, "BackgroundElement"), "ssh-paste.png");
                PostSetupKey(13, 0x1c); // Enter
            }
            else PostSetupKey(27, 1); // Escape
            await Until(() => !(bool)Get(tab, "HasDialog"), "Paste prompt closed");
        }

        await Paste("cancel\n");
        await Answer(false);
        await Paste("한글");
        expected += "한글";
        await Until(() => input() == expected, "Esc cancels a trailing newline and a short paste sends immediately");
        await Paste("uname -s\r\nuptime");
        await Answer(true);
        expected += "uname -s\ruptime";
        await Until(() => input() == expected, "Enter confirms the paste without sending an extra Enter");
        var large = new string('x', 65535) + "😀";
        await Paste(large);
        expected += large;
        await Until(() => input() == expected && !(bool)Get(tab, "HasDialog"),
            "A long single line arrives intact without a prompt");
    }
}

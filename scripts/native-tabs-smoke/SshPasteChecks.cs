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
            Check(input() == expected && Get(dialog, "DefaultButton").ToString() == "Close",
                "Paste waits for explicit confirmation");
            if (accept) Confirm(dialog);
            else Call(dialog, "Hide");
            await Until(() => !(bool)Get(tab, "HasDialog"), "Paste prompt closed");
        }

        await Paste("first\r\nsecond");
        await Answer(false);
        await Paste("한글");
        expected += "한글";
        await Until(() => input() == expected, "Cancel sends nothing and a short paste needs no confirmation");
        var large = new string('x', 65535) + "😀";
        await Paste(large);
        await Answer(true);
        expected += large;
        await Until(() => input() == expected, "Large SSH paste arrives intact without an extra Enter");
    }
}

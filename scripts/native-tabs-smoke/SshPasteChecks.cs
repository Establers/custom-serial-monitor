using System.Text.Json;
using Windows.Foundation;

public static partial class StartupHook
{
    // Drive the real WebView listener without reading or replacing the user's clipboard.
    private static async Task CheckSshPasteAsync(object tab, Func<string> input)
    {
        var web = Get(Get(Field(tab, "_terminal"), "View"), "CoreWebView2");
        var expected = input();
        async Task CheckPaste(string text, string transmitted, string label)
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
            expected += transmitted;
            await Until(() => input() == expected && !(bool)Get(tab, "HasDialog"), label);
        }

        await CheckPaste("한글", "한글", "A short paste sends immediately");
        await CheckPaste("one\n", "one\r", "A trailing newline sends once without a prompt");
        await CheckPaste("uname -s\r\nuptime", "uname -s\ruptime",
            "Multiline paste sends without a prompt or an extra Enter");
        var large = new string('x', 65535) + "😀";
        await CheckPaste(large, large, "A long single line arrives intact without a prompt");
    }
}

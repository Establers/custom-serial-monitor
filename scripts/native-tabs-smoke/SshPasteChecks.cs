using System.Text.Json;
using Windows.Foundation;

public static partial class StartupHook
{
    private static async Task CheckInactiveTerminalAsync(object host, object serial, object tab, Func<string> input)
    {
        var web = Get(Get(Field(tab, "_terminal"), "View"), "CoreWebView2");
        var before = input();
        Call(host, "Select", serial);
        try
        {
            // These look like terminal replies but originate from input or paste.
            await (IAsyncOperation<string>)Call(web, "ExecuteScriptAsync",
                @"terminal.input('\x1b[0n'); post('paste', { data: '\x1b[0n' });")!;
            // Echo the request through the actual PTY and wait for exactly one reply.
            Check((bool)Call(Field(tab, "_session"), "TrySend", "\u001b[5n")!, "Queue terminal status query");
            await Until(() => input() == before + "\u001b[5n\u001b[0n", "Inactive tab sends only the terminal reply");
        }
        finally { Call(host, "Select", tab); }
    }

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

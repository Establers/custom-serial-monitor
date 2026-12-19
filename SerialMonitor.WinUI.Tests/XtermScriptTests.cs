using System.Text.Json;
using SerialMonitor.WinUI.Infrastructure;

namespace SerialMonitor.WinUI.Tests;

public sealed class XtermScriptTests
{
    [Fact]
    public void TerminalMessagesKeepControlCharactersAndSessionBoundariesAsData()
    {
        var dangerous = "\u001b]777;42,1234\a\"</script>\\\t\r\n\u2028\u2029한글😀\ud800";
        foreach (var text in new[] { "", dangerous, new string('x', 2047) + "🚀" + dangerous,
            string.Concat(Enumerable.Repeat(dangerous, 5000)),
            string.Concat(Enumerable.Range(0, 128).Select(i => (char)i)) })
        {
            var json = JsonSerializer.Serialize(text);
            Assert.Equal($$"""{"type":"terminalWrite","requestId":123,"replace":false,"autoScroll":true,"sessionId":0,"text":{{json}}}""",
                XtermScript.AppendMessage(text, true, 123, null));
            Assert.Equal($$"""{"type":"terminalWrite","requestId":456,"replace":false,"autoScroll":false,"sessionId":57,"text":{{json}}}""",
                XtermScript.AppendMessage(text, false, 456, 57));
            Assert.Equal($$"""{"type":"terminalWrite","requestId":9,"replace":true,"autoScroll":false,"sessionId":0,"text":{{json}}}""",
                XtermScript.ReplaceMessage(text, 9));
        }
    }

    [Fact]
    public void OnlyRestoredDeltasRequestImmediateParsing()
    {
        using var restore = JsonDocument.Parse(XtermScript.AppendMessage("한글", false, 1, null, catchUp: true));
        using var live = JsonDocument.Parse(XtermScript.AppendMessage("한글", false, 2, null));
        Assert.True(restore.RootElement.GetProperty("catchUp").GetBoolean());
        Assert.False(restore.RootElement.GetProperty("replace").GetBoolean());
        Assert.Equal("한글", restore.RootElement.GetProperty("text").GetString());
        Assert.False(live.RootElement.TryGetProperty("catchUp", out _));
    }

    [Fact]
    public void LargeRestoreAllocatesOnlyOnePayloadSizedString()
    {
        var rows = string.Concat(Enumerable.Repeat("\u001b]777;987,123\aRX < 한글 🚀\r\n", 8000));
        _ = XtermScript.ReplaceMessage(rows, 1);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var script = XtermScript.ReplaceMessage(rows, 2);
        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.InRange(bytes, 0, 2L * script.Length + 4096);
    }
}

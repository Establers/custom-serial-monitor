using System.Text.Json;
using SerialMonitor.WinUI.Infrastructure;

namespace SerialMonitor.WinUI.Tests;

public sealed class XtermScriptTests
{
    [Fact]
    public void AppendAndReplaceUseJsonEscapingForControlsAndSurrogateBoundaries()
    {
        var dangerous = "\u001b]777;42,1234\a\"</script>\\\t\r\n\u2028\u2029한글😀\ud800";
        foreach (var text in new[] { "", dangerous, new string('x', 2047) + "🚀" + dangerous,
            string.Concat(Enumerable.Repeat(dangerous, 5000)),
            string.Concat(Enumerable.Range(0, 128).Select(i => (char)i)) })
        {
            var json = JsonSerializer.Serialize(text);
            Assert.Equal($"window.serialMonitorAppendLog ? window.serialMonitorAppendLog({json}, true, 123) : false;",
                XtermScript.Append(text, true, 123, null));
            Assert.Equal($"window.serialMonitorAppendDirectOutput && window.serialMonitorAppendDirectOutput({json}, 57, false, 456);",
                XtermScript.Append(text, false, 456, 57));
            Assert.Equal($"window.serialMonitorQueueReplaceChunk && window.serialMonitorCommitReplaceLog && window.serialMonitorQueueReplaceChunk({json}) && window.serialMonitorCommitReplaceLog(false, 9);",
                XtermScript.Replace(text, 9));
        }
    }

    [Fact]
    public void LargeRestoreAllocatesOnlyOnePayloadSizedString()
    {
        var rows = string.Concat(Enumerable.Repeat("\u001b]777;987,123\aRX < 한글 🚀\r\n", 8000));
        _ = XtermScript.Replace(rows, 1);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var script = XtermScript.Replace(rows, 2);
        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.InRange(bytes, 0, 2L * script.Length + 4096);
    }
}

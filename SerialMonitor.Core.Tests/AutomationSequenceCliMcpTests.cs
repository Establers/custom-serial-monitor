using System.Text;
using System.Text.Json;
using SerialMonitor.Core.Automation;

namespace SerialMonitor.Core.Tests;

public sealed partial class AutomationCliMcpTests
{
    [Fact]
    public async Task CliAndMcpRunRxChecksWithOneTxAndExportExactEvidenceCounts()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        await using var gui = await SimulatedGui.StartAsync();
        gui.Device.RxEncoding = "Cp949";
        gui.Device.ResponseOverride = Encoding.GetEncoding(949).GetBytes("갂");
        await using var mcp = await McpSession.StartAsync(gui.InstanceId);
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, """
                {"name":"observe","repeatCount":1,"steps":[
                  {"command":"01","txMode":"hex","captureMs":0,"delayAfterMs":0},
                  {"kind":"rxCheck","rxPattern":"?? 41","delayAfterMs":5000,"delayAfterMatchMs":0},
                  {"kind":"rxCheck","rxPattern":"갂","txMode":"text","delayAfterMs":0},
                  {"kind":"rxCheck","rxPattern":"A","txMode":"text","delayAfterMs":0}
                ]}
                """);
            var (code, saved) = await RunCliAsync("sequence", "save", "--file", path, "--instance", gui.InstanceId);
            Assert.True(code == 0, saved.GetRawText());
            var loaded = await mcp.CallAsync("serial_sequence_get", new { name = "observe" });
            var rx = loaded.GetProperty("structuredContent").GetProperty("data").GetProperty("steps")[1];
            Assert.Equal("?? 41", rx.String("rxPattern"));
            Assert.False(rx.TryGetProperty("command", out _));
            Assert.Equal(0, gui.Device.SendCount);

            var start = await mcp.CallAsync("serial_sequence_start", new { name = "observe", port = "COM7", sessionGeneration = 1 });
            Assert.False(start.GetProperty("isError").GetBoolean(), start.GetRawText());
            var runId = start.GetProperty("structuredContent").GetProperty("data").String("runId");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            JsonElement run;
            do
            {
                var status = await mcp.CallAsync("serial_sequence_status", new { runId });
                run = status.GetProperty("structuredContent").GetProperty("data");
                if (run.String("state") == "running") await Task.Delay(10, timeout.Token);
            } while (run.String("state") == "running");
            Assert.Equal("completed", run.String("state"));
            var steps = run.GetProperty("steps");
            Assert.Equal("matched", steps[1].String("matchStatus"));
            Assert.Equal("not_requested", steps[1].String("sendStatus"));
            Assert.Equal("matched", steps[2].String("matchStatus"));
            Assert.Equal(2, steps[2].GetProperty("matchLength").GetInt32());
            Assert.Equal("not_matched", steps[3].String("matchStatus"));

            var report = await mcp.CallAsync("serial_export_report", new { runId });
            Assert.False(report.GetProperty("isError").GetBoolean(), report.GetRawText());
            var data = report.GetProperty("structuredContent").GetProperty("data");
            Assert.Equal("sequence", data.String("kind"));
            var summary = data.GetProperty("summary");
            Assert.Equal(1, summary.GetProperty("sent").GetInt32());
            Assert.Equal(2, summary.GetProperty("matched").GetInt32());
            Assert.Equal(1, summary.GetProperty("notMatched").GetInt32());
            Assert.True(summary.GetProperty("completeRx").GetBoolean());
            Assert.Equal(1, gui.Device.SendCount);
            Assert.Equal(new byte[] { 1 }, gui.Device.LastTx);
        }
        finally { File.Delete(path); }
    }
}

using System.Text.Json;
using SerialMonitor.Core.Automation;

namespace SerialMonitor.Cli;

internal static class CliReportWriter
{
    // Only a local CLI user chooses the path. The GUI and MCP return bounded
    // JSON and cannot write to a client-supplied destination.
    public static async Task<AutomationResponse> SaveAsync(JsonElement report, string path, CancellationToken token)
    {
        var destination = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(destination) ?? throw new ArgumentException("Choose a report file.");
        var temp = Path.Combine(directory, $".serial-report-{Guid.NewGuid():N}.tmp");
        await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, true))
        {
            try
            {
                await JsonSerializer.SerializeAsync(stream, report, AutomationJson.Options, token);
                await stream.FlushAsync(token);
            }
            catch
            {
                await stream.DisposeAsync();
                File.Delete(temp);
                throw;
            }
        }
        try
        {
            token.ThrowIfCancellationRequested();
            File.Move(temp, destination, overwrite: false);
        }
        finally { File.Delete(temp); }
        return AutomationResponse.Ok(new { path = destination, summary = report.GetProperty("summary") });
    }
}

using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Diagnostics.Runtime;

// Opt-in only. A Windows process snapshot briefly pauses the target. Keep the
// observer, the diagnostic runtime and the snapshot outside the shipping app.
if (args.Length is < 1 or > 2 || !int.TryParse(args[0], out var pid) ||
    (args.Length == 2 && args[1] != "--test"))
    throw new ArgumentException("UiStallTrace <SerialMonitor.WinUI PID> [--test]");
using var app = Process.GetProcessById(pid);
if (!string.Equals(app.ProcessName, "SerialMonitor.WinUI", StringComparison.OrdinalIgnoreCase))
    throw new ArgumentException("Expected the serial monitor process.");
var root = args.Length == 2
    ? Path.Combine(Path.GetTempPath(), "SerialMonitor.WinUI.Tests", "diagnostics")
    : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SerialMonitor", "diagnostics");
var started = app.StartTime.ToUniversalTime();
var dac = Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "mscordaccore.dll");
if (!File.Exists(dac)) throw new FileNotFoundException("Local .NET diagnostics library required.", dac);

var directory = await FindInstanceAsync();
if (directory is null) return;
var request = Path.Combine(directory, "ui_stack_request.txt");
var output = Path.Combine(directory, "last_ui_stack.txt");
long last = -1;
long? sampled = null;
var recent = new Queue<string>();
while (!app.HasExited)
{
    await Task.Delay(50);
    if (!File.Exists(request)) continue;
    string[] fields;
    try { fields = File.ReadAllText(request).Trim().Split(' '); }
    catch (IOException) { continue; } // The app may be replacing the request.
    if (fields.Length != 3 || fields[2] != "waiting" || !int.TryParse(fields[0], out var threadId) ||
        !long.TryParse(fields[1], out var posted) || last == posted) continue;
    last = posted;
    if (sampled.HasValue && Stopwatch.GetElapsedTime(sampled.Value) < TimeSpan.FromSeconds(2)) continue;
    if (app.HasExited) break;
    var now = DateTimeOffset.UtcNow;
    sampled = Stopwatch.GetTimestamp();
    try
    {
        using var target = DataTarget.CreateSnapshotAndAttach(pid);
        var captured = Stopwatch.GetElapsedTime(sampled.Value);
        // A busy disk may deliver a request after the UI has already recovered.
        // Do not attribute an unrelated stack to that delay.
        if (app.HasExited || File.ReadAllText(request).Trim() != string.Join(' ', fields)) continue;
        using var runtime = target.ClrVersions.Single().CreateRuntime(dac);
        var ui = runtime.Threads.Single(t => t.ManagedThreadId == threadId);
        var names = ui.EnumerateStackTrace(false, 48)
            .Select(f => f.Method is { } m ? $"{m.Type?.Name}.{m.Name}" : "[native transition]")
            .ToArray();
        Record($"{now:O} UI thread={threadId} probe={posted} snapshot={captured.TotalMilliseconds:F1}ms" +
            Environment.NewLine + string.Join(Environment.NewLine, names));
    }
    catch (Exception error)
    {
        if (app.HasExited) break;
        Record($"{now:O} snapshot failed: {error.GetType().Name}");
    }
}

void Record(string entry)
{
    if (recent.Count == 3) recent.Dequeue();
    recent.Enqueue(entry);
    File.WriteAllLines(output, recent);
}

async Task<string?> FindInstanceAsync()
{
    while (!app.HasExited)
    {
        if (Directory.Exists(root))
        {
            var dir = Directory.EnumerateDirectories(root, $"instance-{pid}-*")
                .Where(d => Directory.GetCreationTimeUtc(d) >= started.AddSeconds(-1))
                .OrderByDescending(Directory.GetCreationTimeUtc).FirstOrDefault();
            if (dir is not null) return dir;
        }
        await Task.Delay(100);
    }
    return null;
}

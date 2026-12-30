using System.Text;

namespace SerialMonitor.WinUI.Infrastructure;

public static class RuntimeDiagnostics
{
    private static readonly DiagnosticFileWriter Writer = new(WriteTextAsync);

    public static string DirectoryPath { get; } =
        RuntimeInstanceStorage.Current.DiagnosticsDirectory;

    public static string LastErrorPath => Path.Combine(DirectoryPath, "last_runtime_error.txt");

    public static string StartupPath => Path.Combine(DirectoryPath, "last_startup.txt");

    public static string LastShutdownPath => Path.Combine(DirectoryPath, "last_shutdown.txt");

    public static string LastUiDelayPath => Path.Combine(DirectoryPath, "last_ui_delay.txt");

    internal static SshDiagnosticLog Ssh { get; } = new(text => Writer.Enqueue(DiagnosticFile.Ssh, text));

    internal static void RecordUiDelay(UiDelay delay)
    {
        Writer.Enqueue(DiagnosticFile.UiDelay, $"{DateTimeOffset.UtcNow:O} {delay}{Environment.NewLine}");
        if (delay.Pending) Ssh.CaptureStall(delay.DispatchMs, delay.Probe);
    }

    internal static void RecordUiWork(string text) => Writer.Enqueue(DiagnosticFile.UiWork, text);

    internal static void RecordDispatch(long stamp, string stage) =>
        Writer.Enqueue(DiagnosticFile.UiDispatch, $"{DateTimeOffset.UtcNow:O} probe={stamp} {stage}{Environment.NewLine}");

    internal static void RecordPortOwnerProbe(string text) =>
        Writer.Enqueue(DiagnosticFile.PortOwnerProbe, $"{DateTimeOffset.UtcNow:O} {text}{Environment.NewLine}");

    internal static void RecordStackRequest(UiStackRequest request) =>
        Writer.Enqueue(DiagnosticFile.UiStackRequest, request.ToString());

    public static void RecordStartup()
    {
        ClearLastError();
        Writer.Enqueue(DiagnosticFile.Startup, $"Started: {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz}{Environment.NewLine}");
    }

    public static void ClearLastError()
    {
        Writer.Enqueue(DiagnosticFile.Error, null);
    }

    public static void RecordError(string source, Exception exception)
    {
        var builder = new StringBuilder();
        builder.AppendLine($"Time: {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz}");
        builder.AppendLine($"Source: {source}");
        builder.AppendLine(exception.ToString());
        Writer.Enqueue(DiagnosticFile.Error, builder.ToString());
    }

    // A synchronous exception escaping a WinRT timer can terminate in native
    // dispatch before either application-level exception handler sees it.
    internal static void RunTimerTick<T>(T owner, Action<T> tick,
        [System.Runtime.CompilerServices.CallerMemberName] string member = "")
    {
        try { tick(owner); }
        catch (Exception error)
        {
            RecordError($"{typeof(T).Name}.{member} (0x{error.HResult:X8})", error);
            FlushBeforeFatalExit();
            throw;
        }
    }

    public static string ReadLastError()
    {
        try
        {
            return File.Exists(LastErrorPath) ? File.ReadAllText(LastErrorPath) : string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    public static void RecordShutdown(string text)
    {
        Writer.Enqueue(DiagnosticFile.Shutdown, text);
    }

    public static string ReadLastShutdown()
    {
        try
        {
            return File.Exists(LastShutdownPath) ? File.ReadAllText(LastShutdownPath) : string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    public static Task FlushAsync(TimeSpan timeout) => Writer.FlushAsync(timeout);

    // Fatal handlers cannot await before the process exits. Bound their final wait.
    public static void FlushBeforeFatalExit() =>
        FlushAsync(TimeSpan.FromSeconds(1)).GetAwaiter().GetResult();

    private static async Task WriteTextAsync(DiagnosticFile file, string? text)
    {
        var path = file switch
        {
            DiagnosticFile.Error => LastErrorPath,
            DiagnosticFile.Startup => StartupPath,
            DiagnosticFile.Shutdown => LastShutdownPath,
            DiagnosticFile.UiDelay => LastUiDelayPath,
            DiagnosticFile.UiWork => Path.Combine(DirectoryPath, "last_ui_work.txt"),
            DiagnosticFile.UiStackRequest => Path.Combine(DirectoryPath, "ui_stack_request.txt"),
            DiagnosticFile.UiDispatch => Path.Combine(DirectoryPath, "last_ui_dispatch.txt"),
            DiagnosticFile.Ssh => Path.Combine(DirectoryPath, "last_ssh.txt"),
            DiagnosticFile.PortOwnerProbe => Path.Combine(DirectoryPath, "last_port_owner_probe.txt"),
            _ => throw new ArgumentOutOfRangeException(nameof(file))
        };
        if (text is null) { File.Delete(path); return; }
        Directory.CreateDirectory(DirectoryPath);
        await File.WriteAllTextAsync(path, text).ConfigureAwait(false);
    }
}

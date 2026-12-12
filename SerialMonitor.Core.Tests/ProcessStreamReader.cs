namespace SerialMonitor.Core.Tests;

internal static class ProcessStreamReader
{
    // Keep blocking reads off the simulated GUI's worker pool regardless
    // of whether the underlying redirected handle supports async I/O.
    public static Task<string> ReadToEndAsync(StreamReader reader) => Task.Factory.StartNew(
        reader.ReadToEnd, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
}

namespace SerialMonitor.WinUI.Services.LogAnalysis;

internal sealed class AnalysisSpaceException() : IOException("Insufficient temporary disk space for analysis.");

// One analysis writer per tab. All result types share the same disk check
// so hundreds of rule indexes cannot each consume the last free space.
internal sealed class AnalysisStorage(string? directory = null, Func<long>? availableBytes = null)
{
    internal string Directory { get; } = directory ?? Path.GetTempPath();
    private long _untilCheck;
    internal const long ReserveBytes = 32L * 1024 * 1024;

    internal void Reserve(int bytes)
    {
        if (_untilCheck < bytes)
        {
            long available = availableBytes?.Invoke() ?? FreeSpace(Directory);
            if (available < ReserveBytes + bytes)
                throw new AnalysisSpaceException();
            _untilCheck = Math.Min(4 * 1024 * 1024, available - ReserveBytes);
        }
        _untilCheck -= bytes;
    }

    private static long FreeSpace(string path)
    {
        var root = Path.GetPathRoot(path);
        // DriveInfo accepts drive letters. For UNC paths rely on the file
        // system's write result instead of rejecting a working directory.
        return root?.Length == 3 && root[1] == ':' ? new DriveInfo(root).AvailableFreeSpace : long.MaxValue;
    }
}

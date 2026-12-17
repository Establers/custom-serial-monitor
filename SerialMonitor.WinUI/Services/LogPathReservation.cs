using System.Collections.Concurrent;

namespace SerialMonitor.WinUI.Services;

// A pending capture or export has no file handle yet. Coordinate those paths
// with segment creation without making the writer call into the UI dispatcher.
internal sealed class LogPathReservation : IDisposable
{
    private static readonly ConcurrentDictionary<string, LogPathReservation> Reservations =
        new(StringComparer.OrdinalIgnoreCase);

    private LogPathReservation(string path) => FullPath = Path.GetFullPath(path);

    public string FullPath { get; }

    public static LogPathReservation? TryAcquire(string path)
    {
        var reservation = new LogPathReservation(path);
        return Reservations.TryAdd(reservation.FullPath, reservation) ? reservation : null;
    }

    public static LogPathReservation Acquire(string path) =>
        TryAcquire(path) ?? throw new IOException($"Log destination is already in use: {path}");

    public void Dispose() => Reservations.TryRemove(new KeyValuePair<string, LogPathReservation>(FullPath, this));
}

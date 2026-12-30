namespace SerialMonitor.WinUI.Services;

/// <summary>A response-window reservation bound to one transport connection.</summary>
public interface ISerialExclusiveSession : IAsyncDisposable
{
    long Generation { get; }

    // Stopwatch ticks for the last successful driver write on this reservation.
    // In-memory implementations can reply inline without a driver clock.
    long? LastWriteCompletedTimestamp => null;

    // Earliest eligible RX is strictly after this boundary. A native transport
    // can distinguish an inline completion from a pending driver operation.
    long? LastResponseFenceTimestamp => LastWriteCompletedTimestamp;

    Task SendAsync(byte[] payload, CancellationToken cancellationToken);

    // Fail closed after an unverified exchange without retiring a replacement
    // connection that happened to appear while cleanup waited for the driver.
    Task DisconnectAsync(CancellationToken cancellationToken);
}

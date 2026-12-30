using System.Buffers;
using System.Diagnostics;
using SerialMonitor.WinUI.Infrastructure;

namespace SerialMonitor.WinUI.Models;

// The parser may reach its timer while the driver is still collecting
// the next interval read. Publish only the first observation, never data.
internal sealed class NativeReadProgress
{
    private long _started;
    private FullReadWindow _window;
    internal long Started => Volatile.Read(ref _started);
    internal void Begin(long timestamp) => Volatile.Write(ref _started, timestamp);
    // A full native read may leave a known suffix in the driver. Only the
    // single RX producer sets and consumes that hint. The parser sees Started.
    internal void ObserveFullRead(long completedAt, long observed, uint queued)
    {
        _window = new(completedAt, queued == 0 ? 0 : observed, queued);
        if (queued != 0) Begin(observed);
    }

    internal FullReadWindow TakeFullRead(bool stillQueued)
    {
        var window = _window;
        _window = default;
        if (stillQueued) return window;
        if (window.BufferedAt != 0) Abandon();
        return default;
    }

    internal void Abandon()
    {
        _window = default;
        Volatile.Write(ref _started, 0);
    }

    internal bool ContinuesGroup(long lastCompletion, TimeSpan timeout)
    {
        var started = Started;
        return started > lastCompletion && Stopwatch.GetElapsedTime(lastCompletion, started) < timeout;
    }
}

internal sealed record BridgeLogChunk(
    byte[] Bytes,
    RxDisplayMode Mode,
    RxEncodingMode TerminalEncoding,
    long StreamVersion,
    TaskCompletionSource<long>? FlushCompletion = null,
    RuleReceipt? Receipt = null,
    DateTimeOffset ReceivedAt = default,
    TaskCompletionSource? Admission = null,
    bool Interleaved = false);

public sealed class ReceivedByteChunk : IDisposable
{
    internal const int MaxParserChunkBytes = 1024 * 1024;
    // Either a private byte array or an unexposed, stable capture buffer.
    // A parser rental initially has neither.
    private object? _owned;
    private byte[]? _rental;
    private ArrayPool<byte>? _pool;

    public ReceivedByteChunk(
        byte[] bytes,
        long receivedTimestamp,
        bool endsAtNativeIdleBoundary = false,
        long? streamOffset = null,
        DateTimeOffset? receivedAt = null)
    {
        _owned = bytes ?? throw new ArgumentNullException(nameof(bytes));
        Length = bytes.Length;
        ReceivedTimestamp = receivedTimestamp;
        // Convert once so raw observers and the delayed log pipeline use the
        // exact same wall-clock observation time, including queued native RX.
        ReceivedAt = receivedAt ?? ResolveReceiptTime(receivedTimestamp, TimeProvider.System);
        EndsAtNativeIdleBoundary = endsAtNativeIdleBoundary;
        StreamOffset = streamOffset;
    }

    internal static DateTimeOffset ResolveReceiptTime(long timestamp, TimeProvider clock)
    {
        if (timestamp <= 0) return clock.GetLocalNow();
        // A pause between reading wall time and sampling elapsed time would
        // otherwise subtract that pause from an already completed read.
        // Pair the clocks tightly, with a bounded retry on preemption.
        var before = clock.GetTimestamp();
        var wall = clock.GetLocalNow();
        var after = clock.GetTimestamp();
        for (int i = 0; i < 2 && after - before > clock.TimestampFrequency / 10_000; i++)
        {
            var start = clock.GetTimestamp();
            var now = clock.GetLocalNow();
            var end = clock.GetTimestamp();
            if (end - start >= after - before) continue;
            (before, wall, after) = (start, now, end);
        }
        return wall - clock.GetElapsedTime(timestamp, before + (after - before) / 2);
    }

    // Only the parser owns a rental. Bytes materializes a stable, exact-length
    // snapshot for observers that retain it across asynchronous work.
    public int Length { get; private init; }
    public ReadOnlyMemory<byte> Memory =>
        (_rental ?? Bytes).AsMemory(0, Length);

    public byte[] Bytes => Volatile.Read(ref _owned) switch
    {
        byte[] bytes => bytes,
        CaptureBuffer shared => shared.Materialize(this),
        _ => CopyRental()
    };

    private byte[] CopyRental()
    {
        var rental = _rental ?? throw new ObjectDisposedException(nameof(ReceivedByteChunk));
        var copy = rental.AsSpan(0, Length).ToArray();
        return (byte[]?)Interlocked.CompareExchange(ref _owned, copy, null) ?? copy;
    }

    // Ordered log input only. This record is never a device observation,
    // protocol capture, or part of the physical transport's stream offsets.
    internal BridgeLogChunk? External { get; init; }
    internal NativeReadProgress? Progress { get; private init; }
    public HexBoundaryRisk BoundaryRisk { get; private init; }
    internal long FirstObserved { get; private init; }
    // Only interval reads include the driver's idle wait. Keep immediate
    // Terminal/HEX switching on the original completion clock.
    private long BufferedAt { get; init; }
    internal long GroupTimestamp => Progress is null ? ReceivedTimestamp
        : BufferedAt > 0 ? BufferedAt : FirstObserved > 0 ? FirstObserved : ReceivedTimestamp;
    internal bool FollowsOverrun { get; private init; }
    internal long TxStart { get; private init; }
    internal int Capacity => _rental?.Length ?? Length;

    internal static ReceivedByteChunk Rent(ReadOnlySpan<byte> source, long timestamp, bool idle, long offset,
        ArrayPool<byte>? pool = null, NativeReadProgress? progress = null, long firstObserved = 0, long txStart = 0,
        bool followsOverrun = false, long bufferedAt = 0, HexBoundaryRisk boundaryRisk = HexBoundaryRisk.None)
    {
        pool ??= ArrayPool<byte>.Shared;
        var buffer = pool.Rent(source.Length);
        source.CopyTo(buffer);
        return new ReceivedByteChunk(Array.Empty<byte>(), timestamp, idle, offset)
        {
            _owned = null,
            _rental = buffer,
            _pool = pool,
            Progress = progress,
            FirstObserved = firstObserved,
            BufferedAt = bufferedAt,
            BoundaryRisk = boundaryRisk,
            FollowsOverrun = followsOverrun,
            TxStart = txStart,
            Length = source.Length
        };
    }

    // Retained captures must survive parser disposal. Multicast observers
    // share one private copy only until they request bytes. Even ReadOnlyMemory
    // can expose its array, so detach on either accessor, never on metadata.
    internal sealed class CaptureBuffer(ReadOnlyMemory<byte> source, int remaining)
    {
        private readonly byte[] _data = source.ToArray();

        internal byte[] Materialize(ReceivedByteChunk snapshot)
        {
            lock (this)
            {
                if (snapshot._owned is byte[] existing) return existing;
                // Finish copying before the last caller can mutate the original.
                var owned = --remaining == 0 ? _data : _data.AsSpan().ToArray();
                Volatile.Write(ref snapshot._owned, owned);
                return owned;
            }
        }
    }

    internal long BacklogSince { get; private init; }
    internal ReceivedByteChunk Snapshot(long backlogSince = 0, CaptureBuffer? shared = null) =>
        new(Array.Empty<byte>(), ReceivedTimestamp,
            EndsAtNativeIdleBoundary, receivedAt: ReceivedAt)
        {
            _owned = shared ?? (object)Memory.ToArray(),
            Length = Length,
            FirstObserved = FirstObserved,
            BoundaryRisk = BoundaryRisk,
            BacklogSince = backlogSince,
            FollowsOverrun = FollowsOverrun
        };

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _rental, null) is { } buffer)
            _pool!.Return(buffer);
    }

    public long ReceivedTimestamp { get; }

    public DateTimeOffset ReceivedAt { get; }

    // Parser-only position in this transport session, including omitted bytes.
    // Raw capture/bridge observers receive the original chunk unchanged.
    public long? StreamOffset { get; }

    // True only when the transport has already waited for the configured
    // inter-byte idle timeout. LogPipeline can then close the HEX group
    // without applying the same timeout a second time.
    public bool EndsAtNativeIdleBoundary { get; }

    public static ReceivedByteChunk Capture(byte[] bytes) =>
        new(bytes, Stopwatch.GetTimestamp());

    public static ReceivedByteChunk CaptureAt(
        byte[] bytes,
        long receivedTimestamp,
        bool endsAtNativeIdleBoundary = false) =>
        new(bytes, receivedTimestamp, endsAtNativeIdleBoundary);
}

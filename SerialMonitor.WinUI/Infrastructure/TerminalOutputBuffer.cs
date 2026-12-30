using System.Text;
using SerialMonitor.WinUI.Models;

namespace SerialMonitor.WinUI.Infrastructure;

// One copy out of the parser lease. The xterm append gate serializes consumers.
// A batch stays charged until decoding finishes, so RX cannot overwrite it.
internal sealed class TerminalOutputBuffer(long serialGeneration, RxEncodingMode encoding,
    TerminalInputSession? input = null)
{
    internal const int MaxPendingBytes = 1024 * 1024;
    internal const int MaxBatchBytes = 32 * 1024;
    private const int MaxPendingGaps = 1024;
    private readonly object _gate = new();
    private readonly byte[] _ring = GC.AllocateUninitializedArray<byte>(MaxPendingBytes);
    private readonly Queue<long> _gaps = new();
    private readonly StreamingEncodingDecoder _decoder = new(encoding);
    private long _read;
    private int _pendingBytes;
    private bool _stopped;
    private string? _error;

    internal int PendingBytes { get { lock (_gate) return _pendingBytes; } }
    internal string? Error { get { lock (_gate) return _error; } }

    internal void Offer(long generation, ReceivedByteChunk chunk)
    {
        if (generation != serialGeneration || chunk.Length == 0) return;
        lock (_gate)
        {
            if (_stopped) return;
            if (chunk.Length > MaxPendingBytes - _pendingBytes || chunk.FollowsOverrun && _gaps.Count >= MaxPendingGaps)
            {
                // Stop only the input paired with this ring. The UI may be
                // hidden, waiting for a render acknowledgement or on a new tab.
                input?.Stop();
                _error = "Direct input stopped: receive display queue is full. RX logging continues.";
                StopCore();
                return;
            }

            var end = _read + _pendingBytes;
            if (chunk.FollowsOverrun) _gaps.Enqueue(end);
            var start = (int)(end % MaxPendingBytes);
            var bytes = chunk.Memory.Span;
            var first = Math.Min(bytes.Length, MaxPendingBytes - start);
            bytes[..first].CopyTo(_ring.AsSpan(start));
            bytes[first..].CopyTo(_ring);
            _pendingBytes += bytes.Length;
        }
    }

    internal string Drain(out string? error, int limit = MaxBatchBytes)
    {
        int count;
        long start;
        List<long>? gaps = null;
        lock (_gate)
        {
            error = _error;
            if (_stopped || _pendingBytes == 0 || limit <= 0) return "";
            count = Math.Min(_pendingBytes, Math.Min(limit, MaxBatchBytes));
            start = _read;
            while (_gaps.TryPeek(out var gap) && gap < start + count)
                (gaps ??= []).Add(_gaps.Dequeue());
        }

        string text;
        if (gaps is null) text = Decode(start, count, false);
        else
        {
            var builder = new StringBuilder(count);
            long cursor = start;
            foreach (var gap in gaps)
            {
                // Flush a stranded multibyte character and cancel any incomplete
                // ANSI escape in the terminal parser before showing later bytes.
                builder.Append(Decode(cursor, (int)(gap - cursor), true)).Append('\x18');
                cursor = gap;
            }
            text = builder.Append(Decode(cursor, (int)(start + count - cursor), false)).ToString();
        }

        lock (_gate)
        {
            error = _error;
            if (_stopped) return "";
            _pendingBytes -= count;
            _read += count;
        }
        return text;
    }

    private string Decode(long offset, int length, bool flush)
    {
        var index = (int)(offset % MaxPendingBytes);
        var first = Math.Min(length, MaxPendingBytes - index);
        var text = _decoder.Decode(_ring.AsSpan(index, first), flush && first == length).Text;
        return first == length ? text : text + _decoder.Decode(_ring.AsSpan(0, length - first), flush).Text;
    }

    internal string? Stop()
    {
        lock (_gate)
        {
            StopCore();
            return _error;
        }
    }

    private void StopCore()
    {
        _stopped = true;
        _gaps.Clear();
        _pendingBytes = 0;
    }
}

using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace SerialMonitor.WinUI.Services.LogAnalysis;

// One writer. The small pending tail is visible to readers as soon as Add returns.
// Fixed-width rows have stable 64-bit positions, even for a multi-GB result.
internal sealed class AnalysisIndex<T>(AnalysisStorage? storage = null) : IDisposable where T : unmanaged
{
    private readonly T[] _tail = new T[512];
    private readonly Lock _gate = new();
    private Microsoft.Win32.SafeHandles.SafeFileHandle? _handle;
    private long _base, _count;
    internal long Count => Volatile.Read(ref _count);
    internal long Size => Count * Unsafe.SizeOf<T>();

    internal void Add(T value)
    {
        lock (_gate)
        {
            if (_count == _base + _tail.Length)
            {
                storage?.Reserve(Unsafe.SizeOf<T>() * _tail.Length);
                _handle ??= File.OpenHandle(Path.Combine(storage?.Directory ?? Path.GetTempPath(), $"SerialMonitor-{Guid.NewGuid():N}.idx"),
                    FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, FileOptions.DeleteOnClose | FileOptions.RandomAccess);
                RandomAccess.Write(_handle, MemoryMarshal.AsBytes(_tail.AsSpan()), Offset(_base));
                _base = _count;
            }
            _tail[_count - _base] = value;
            Volatile.Write(ref _count, _count + 1);
        }
    }

    private static long Offset(long index) => checked(index * Unsafe.SizeOf<T>());

    internal T this[long index]
    {
        get
        {
            T result = default;
            Read(index, MemoryMarshal.CreateSpan(ref result, 1));
            return result;
        }
        set
        {
            lock (_gate)
            {
                if (index < 0 || index >= _count) throw new ArgumentOutOfRangeException(nameof(index));
                if (index >= _base) _tail[index - _base] = value;
                else RandomAccess.Write(_handle!, MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref value, 1)), Offset(index));
            }
        }
    }

    internal void Read(long start, Span<T> destination)
    {
        lock (_gate)
        {
            if (start < 0 || start > _count - destination.Length) throw new ArgumentOutOfRangeException(nameof(start));
            int disk = (int)Math.Clamp(_base - start, 0, destination.Length);
            if (disk > 0)
            {
                var bytes = MemoryMarshal.AsBytes(destination[..disk]);
                long at = Offset(start);
                while (!bytes.IsEmpty)
                {
                    var n = RandomAccess.Read(_handle!, bytes, at);
                    if (n == 0) throw new EndOfStreamException();
                    bytes = bytes[n..];
                    at += n;
                }
            }
            if (disk < destination.Length)
                _tail.AsSpan((int)(start + disk - _base), destination.Length - disk).CopyTo(destination[disk..]);
        }
    }

    internal long LowerBound(Func<T, bool> before)
    {
        long left = 0, right = Count;
        while (left < right)
        {
            long mid = left + (right - left) / 2;
            if (before(this[mid])) left = mid + 1;
            else right = mid;
        }
        return left;
    }

    public void Dispose() => _handle?.Dispose();
}

// Rank/select over groups of 64 source rows. Empty groups cost nothing.
// A result matching every line never needs an object per match.
internal sealed class MatchedRows(AnalysisStorage? storage = null) : IDisposable
{
    private readonly record struct Group(long First, long Through, ulong Bits);
    private readonly AnalysisIndex<Group> _index = new(storage);
    private long _first;
    private ulong _bits;
    internal long Count { get; private set; }
    internal long Size => _index.Size;

    internal void Add(long row)
    {
        long first = (row - 1) & ~63L;
        if (first != _first) Finish();
        _first = first;
        _bits |= 1UL << (int)(row - first - 1);
        Count++;
    }

    internal void Finish()
    {
        if (_bits == 0) return;
        _index.Add(new(_first, Count, _bits));
        _bits = 0;
    }

    internal long[] Page(long skip, int take)
    {
        if (skip < 0 || skip >= Count) return [];
        var rows = new long[Math.Min(take, Count - skip)];
        int used = 0;
        var pos = _index.LowerBound(g => g.Through <= skip);
        while (used < rows.Length)
        {
            var group = _index[pos++];
            var bits = group.Bits;
            long rank = group.Through - BitOperations.PopCount(bits);
            while (bits != 0 && used < rows.Length)
            {
                if (rank++ >= skip) rows[used++] = group.First + BitOperations.TrailingZeroCount(bits) + 1;
                bits &= bits - 1;
            }
        }
        return rows;
    }

    internal long Rank(long row)
    {
        long i = _index.LowerBound(g => g.First + 64 < row);
        if (i == _index.Count) return Count;
        var group = _index[i];
        int shift = (int)Math.Clamp(row - group.First - 1, 0, 63);
        return group.Through - BitOperations.PopCount(group.Bits >> shift);
    }

    internal bool Contains(long row)
    {
        long i = _index.LowerBound(g => g.First + 64 < row);
        if (i == _index.Count) return false;
        var group = _index[i];
        return row > group.First && (group.Bits & (1UL << (int)(row - group.First - 1))) != 0;
    }

    // Ordered filtering must not binary-search a file once per record. Each
    // reader owns its own small buffer, even if another reader changes pages.
    internal sealed class Membership(MatchedRows matches)
    {
        private readonly Group[] _groups = new Group[128];
        private long _next, _previous;
        private int _current, _count;

        internal bool Contains(long row)
        {
            if (_previous == 0 || row < _previous || row - _previous > 8192)
            {
                _next = matches._index.LowerBound(g => g.First + 64 < row);
                _current = _count = 0;
            }
            _previous = row;
            while (true)
            {
                if (_current == _count)
                {
                    _current = 0;
                    _count = (int)Math.Min(_groups.Length, matches._index.Count - _next);
                    if (_count == 0) return false;
                    matches._index.Read(_next, _groups.AsSpan(0, _count));
                    _next += _count;
                }
                var group = _groups[_current];
                if (row <= group.First) return false;
                if (row <= group.First + 64) return (group.Bits & (1UL << (int)(row - group.First - 1))) != 0;
                _current++;
            }
        }
    }

    public void Dispose() => _index.Dispose();
}

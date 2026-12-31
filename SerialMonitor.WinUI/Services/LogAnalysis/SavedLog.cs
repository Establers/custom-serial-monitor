using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;

namespace SerialMonitor.WinUI.Services.LogAnalysis;

internal readonly record struct ScanProgress(long Bytes, long Total, long Rows, long Events, long Packets);
internal readonly record struct LogBlock(int File, long Offset, long Line, long First, int Rows, int Length,
    long MinTime, long MaxTime, ulong Signature, long PreviewSlot, RecordIssue Issue, bool Validated)
{
    internal long Last => First + Rows - 1;
}

// Checkpoints refer to the original UTF-8 bytes. Only the scrolling projection
// of long records is indexed separately, never the complete decoded log.
internal sealed class SavedLog(SavedLogSource[] sources, LogInterpretation mode, AnalysisStorage storage) : IDisposable
{
    internal SavedLog(SavedLogSource[] sources, LogInterpretation mode) : this(sources, mode, new()) { }
    internal const int Chunk = 128 * 1024;
    internal AnalysisStorage Storage { get; } = storage;
    private readonly AnalysisIndex<LogBlock> _blocks = new(storage);
    private WidePreviews? _previews;
    private long _rows;
    internal SavedLogSource[] Files => sources;
    internal LogInterpretation Mode => mode;
    internal long Rows => Volatile.Read(ref _rows);
    internal long Length { get; } = sources.Sum(s => s.Length);
    internal long IndexBytes => _blocks.Size + (_previews?.Size ?? 0);
    internal long[] FileStarts { get; } = new long[sources.Length];
    internal Cursor OpenCursor(CancellationToken token) => new(this, token);

    // Readers move between thread-pool threads. A process-wide array pool
    // otherwise holds on to one large raw buffer per thread and size class.
    // Keep at most one spare per opened log, and release it with that log.
    private sealed class Scratch
    {
        internal byte[] Data = [];
        internal int[] Starts = [];
    }

    private Scratch? _spare;

    public void Dispose()
    {
        _previews?.Dispose();
        _previews = null;
        _blocks.Dispose();
        _spare = null;
    }

    internal long FileRow(string name, long line)
    {
        if (line < 1) return 0;
        int index = Array.FindIndex(Files, f => f.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (index < 0 || Array.FindIndex(Files, index + 1, f => f.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) >= 0)
            return 0;
        long limit = index + 1 < Files.Length && FileStarts[index + 1] > 0 ? FileStarts[index + 1] - 1 : Rows;
        long start = FileStarts[index];
        return start > 0 && line <= limit - start + 1 ? start + (line - 1) : 0;
    }

    internal static ulong Signature(ReadOnlySpan<byte> data)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(data, hash);
        return BinaryPrimitives.ReadUInt64LittleEndian(hash);
    }

    internal void Build(Action<SavedRecord> visit, Action<long> publish, CancellationToken token)
    {
        long finished = 0;
        var buffer = new byte[Chunk];
        for (int f = 0; f < sources.Length; f++)
        {
            token.ThrowIfCancellationRequested();
            var input = sources[f];
            FileStarts[f] = Rows + 1;
            using var file = SavedLogSource.Open(input.Path);
            if (file.Length < input.Length) throw new IOException("Log file truncated. Reload the file.");
            long line = 1, offset = 0;
            int carried = 0;
            while (offset < input.Length)
            {
                token.ThrowIfCancellationRequested();
                int used = carried;
                int length = 0;
                var issue = RecordIssue.None;
                while (length == 0)
                {
                    token.ThrowIfCancellationRequested();
                    int need = (int)Math.Min(Math.Min(Chunk, buffer.Length - used), input.Length - offset - used);
                    SavedLogSource.ReadBlock(file, buffer.AsMemory(used, need), token);
                    if (offset == 0 && used == 0 && Signature(buffer.AsSpan(0, need)) != input.PreviewSignature)
                        throw new IOException("Log file changed since preview. Reload the file.");
                    int end = buffer.AsSpan(used, need).LastIndexOf((byte)10);
                    if (end >= 0) end += used;
                    used += need;
                    // Ordinary blocks are about 128KiB. Grow only for one long record.
                    if (end >= 0) length = end + 1;
                    else if (offset + used == input.Length) { length = used; issue = RecordIssue.Incomplete; }
                    else if (used >= SavedRecord.MaxRecordBytes)
                    {
                        issue = RecordIssue.TooLong;
                        length = used;
                    }
                    else if (used == buffer.Length) Array.Resize(ref buffer, buffer.Length * 2);
                }

                long advance = length;
                if (issue == RecordIssue.TooLong)
                {
                    // Bounded preview. Skip the rest of this physical line without
                    // accumulating it or mistaking embedded text for another header.
                    var skip = new byte[Chunk];
                    while (offset + advance < input.Length)
                    {
                        token.ThrowIfCancellationRequested();
                        int n = (int)Math.Min(skip.Length, input.Length - offset - advance);
                        SavedLogSource.ReadBlock(file, skip.AsMemory(0, n), token);
                        int at = skip.AsSpan(0, n).IndexOf((byte)10);
                        if (at >= 0) { advance += at + 1; file.Position = offset + advance; break; }
                        advance += n;
                    }
                    length = 512;
                    used = length;
                }

                var bytes = buffer.AsSpan(0, length);
                long min = long.MaxValue, max = long.MinValue;
                int count = 0;
                bool validated = true;
                long first = Rows + 1;
                int start = 0;
                while (start < length)
                {
                    token.ThrowIfCancellationRequested();
                    int n = bytes[start..].IndexOf((byte)10);
                    if (n < 0) n = length - start;
                    var record = SavedRecord.Parse(first + count, f, line + count, bytes.Slice(start, n), mode, issue);
                    validated &= record.Issue == RecordIssue.None;
                    if (record.Line is { } parsed)
                    {
                        min = Math.Min(min, parsed.Timestamp.Ticks);
                        max = Math.Max(max, parsed.Timestamp.Ticks);
                    }
                    visit(record);
                    count++;
                    start += n + 1;
                }
                long prefix = validated && length >= Chunk / 2 && count <= 16 && input.ChangeTime != 0
                    ? (_previews ??= new(Storage)).Add(first, bytes) : 0;
                _blocks.Add(new(f, offset, line, first, count, length, min, max, Signature(bytes), prefix, issue, validated));
                line += count;
                offset += advance;
                Volatile.Write(ref _rows, first + count - 1);
                publish(finished + offset);
                carried = used - length;
                if (carried > 0) buffer.AsSpan(length, carried).CopyTo(buffer);
            }
            finished += input.Length;
        }
    }

    internal sealed class Cursor(SavedLog source, CancellationToken cancellation) : IDisposable
    {
        private FileStream? _stream;
        private int _file = -1;
        private Scratch? _scratch = Interlocked.Exchange(ref source._spare, null) ?? new();
        private byte[] Data => _scratch!.Data;
        private int[] Starts => _scratch!.Starts;
        private LogBlock _current;
        private long _blockIndex = -1;
        private bool _prefixOnly;
        private SavedRecord _last;

        private void Load(LogBlock block, long index = -1, bool scrolling = false)
        {
            cancellation.ThrowIfCancellationRequested();
            // Neither a failed read nor a checked prefix can validate a
            // previously decoded record after switching blocks.
            _current = default;
            _last = default;
            _blockIndex = -1;
            if (_file != block.File)
            {
                _stream?.Dispose();
                _file = -1;
                // A viewport jumps in both directions. SequentialScan can
                // evict the pages we are about to revisit on a reversal.
                _stream = SavedLogSource.Open(source.Files[block.File].Path, randomAccess: scrolling);
                _file = block.File;
            }
            var input = source.Files[_file];
            long size = _stream!.Length;
            if (size < input.Length) throw new IOException("Log file truncated.");
            // Only the scrolling projection may use a cached prefix. When
            // metadata changes (including append) verify the full block.
            bool prefix = scrolling && block.PreviewSlot > 0 && size == input.Length &&
                input.SameVersion(_stream.SafeFileHandle);
            int length = prefix ? WidePreviews.BlockSize : block.Length;
            if (Data.Length < length)
                _scratch!.Data = new byte[BitOperations.RoundUpToPowerOf2((uint)length)];
            var bytes = Data.AsSpan(0, length);
            if (prefix)
            {
                source._previews!.Read(block.PreviewSlot, block.First, bytes);
            }
            else
            {
                _stream.Position = block.Offset;
                SavedLogSource.ReadBlock(_stream, Data.AsMemory(0, length), cancellation);
                if (Signature(bytes) != block.Signature) throw new IOException("Log file changed. Reload the file.");
            }
            if (Starts.Length < block.Rows + 1)
                _scratch!.Starts = new int[BitOperations.RoundUpToPowerOf2((uint)block.Rows + 1)];
            int p = 0;
            for (int i = 0; i < block.Rows; i++)
            {
                Starts[i] = p;
                int n = bytes[p..].IndexOf((byte)10);
                p = n == -1 ? bytes.Length + 1 : p + n + 1;
            }
            Starts[block.Rows] = p;
            _current = block;
            _blockIndex = index;
            _prefixOnly = prefix;
        }

        private int Locate(long row, bool scrolling = false)
        {
            if (row < 1 || row > source.Rows) throw new ArgumentOutOfRangeException(nameof(row));
            if (row < _current.First || row > _current.Last)
            {
                long index = _blockIndex >= 0 && row == _current.Last + 1
                    ? _blockIndex + 1 : source._blocks.LowerBound(b => b.Last < row);
                Load(source._blocks[index], index, scrolling);
            }
            else if (_prefixOnly && !scrolling) Load(_current, _blockIndex);
            return checked((int)(row - _current.First));
        }

        internal RecordPreview Preview(long row, bool scrolling = false)
        {
            int i = Locate(row, scrolling);
            return SavedRecord.Preview(row, _file, _current.Line + i,
                Data.AsSpan(Starts[i], Starts[i + 1] - Starts[i] - 1), source.Mode, _current.Issue, _current.Validated);
        }

        internal SavedRecord Read(long row)
        {
            if (row > 0 && _last.Number == row) return _last;
            int i = Locate(row);
            return _last = SavedRecord.Parse(row, _file, _current.Line + i, Data.AsSpan(Starts[i], Starts[i + 1] - Starts[i] - 1),
                source.Mode, _current.Issue);
        }

        // Borrowed until the next read on this cursor. Await the write before
        // loading another block to avoid a payload allocation for every row.
        internal ReadOnlyMemory<byte> ExportRow(long row)
        {
            int i = Locate(row);
            if (_current.Issue != RecordIssue.None) throw new IOException("Incomplete or oversized record.");
            return Data.AsMemory(Starts[i], Starts[i + 1] - Starts[i]);
        }

        internal void Scan(Action<SavedRecord> visit, CancellationToken token, Action<long>? progress = null)
        {
            long end = source.Rows;
            for (long i = 0, row = 1; row <= end; i++)
            {
                token.ThrowIfCancellationRequested();
                Load(source._blocks[i]);
                while (row <= _current.Last)
                {
                    token.ThrowIfCancellationRequested();
                    visit(Read(row++));
                }
                progress?.Invoke(row - 1);
            }
        }

        internal long AtTime(DateTime target, CancellationToken token)
        {
            long bestRow = 0, bestTime = long.MaxValue;
            for (long i = 0; i < source._blocks.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var block = source._blocks[i];
                if (block.MinTime >= bestTime || block.MaxTime < target.Ticks) continue;
                Load(block);
                for (long r = block.First; r <= block.Last; r++)
                {
                    token.ThrowIfCancellationRequested();
                    if (Read(r).Line?.Timestamp.Ticks is long ticks && ticks >= target.Ticks && ticks < bestTime)
                    {
                        bestTime = ticks;
                        bestRow = r;
                        if (bestTime == target.Ticks) return r;
                    }
                }
            }
            return bestRow;
        }

        public void Dispose()
        {
            if (_scratch == null) return;
            Array.Clear(Data);
            Interlocked.CompareExchange(ref source._spare, _scratch, null);
            _scratch = null;
            _last = default;
            _stream?.Dispose();
        }
    }
}

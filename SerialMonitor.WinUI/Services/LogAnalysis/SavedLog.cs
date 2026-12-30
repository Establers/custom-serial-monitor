using System.Buffers.Binary;
using System.Security.Cryptography;

namespace SerialMonitor.WinUI.Services.LogAnalysis;

internal readonly record struct ScanProgress(long Bytes, long Total, long Rows, long Events, long Packets);
internal readonly record struct LogBlock(int File, long Offset, long Line, long First, int Rows, int Length,
    long MinTime, long MaxTime, ulong Signature, RecordIssue Issue)
{
    internal long Last => First + Rows - 1;
}

// Checkpoints refer to the original UTF-8 bytes. Scratch files contain positions,
// never a second copy of the complete decoded log.
internal sealed class SavedLog(SavedLogSource[] sources, LogInterpretation mode, AnalysisStorage storage) : IDisposable
{
    internal SavedLog(SavedLogSource[] sources, LogInterpretation mode) : this(sources, mode, new()) { }
    internal const int Chunk = 128 * 1024;
    internal AnalysisStorage Storage { get; } = storage;
    private readonly AnalysisIndex<LogBlock> _blocks = new(storage);
    private long _rows;
    internal SavedLogSource[] Files => sources;
    internal LogInterpretation Mode => mode;
    internal long Rows => Volatile.Read(ref _rows);
    internal long Length { get; } = sources.Sum(s => s.Length);
    internal long IndexBytes => _blocks.Size;
    internal long[] FileStarts { get; } = new long[sources.Length];
    internal Cursor OpenCursor(CancellationToken token) => new(this, token);
    public void Dispose() => _blocks.Dispose();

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
                long first = Rows + 1;
                int start = 0;
                while (start < length)
                {
                    token.ThrowIfCancellationRequested();
                    int n = bytes[start..].IndexOf((byte)10);
                    if (n < 0) n = length - start;
                    var record = SavedRecord.Parse(first + count, f, line + count, bytes.Slice(start, n), mode, issue);
                    if (record.Line is { } parsed)
                    {
                        min = Math.Min(min, parsed.Timestamp.Ticks);
                        max = Math.Max(max, parsed.Timestamp.Ticks);
                    }
                    visit(record);
                    count++;
                    start += n + 1;
                }
                _blocks.Add(new(f, offset, line, first, count, length, min, max, Signature(bytes), issue));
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
        private byte[] _data = new byte[Chunk];
        private int[] _starts = new int[4096];
        private LogBlock _current;
        private SavedRecord _last;

        private void Load(LogBlock block)
        {
            cancellation.ThrowIfCancellationRequested();
            if (_file != block.File)
            {
                _stream?.Dispose();
                _file = block.File;
                _stream = SavedLogSource.Open(source.Files[_file].Path);
            }
            if (_stream!.Length < source.Files[_file].Length) throw new IOException("Log file truncated.");
            if (_data.Length < block.Length) _data = new byte[block.Length];
            var bytes = _data.AsSpan(0, block.Length);
            _stream.Position = block.Offset;
            SavedLogSource.ReadBlock(_stream, _data.AsMemory(0, block.Length), cancellation);
            if (Signature(bytes) != block.Signature) throw new IOException("Log file changed. Reload the file.");
            if (_starts.Length < block.Rows + 1) _starts = new int[block.Rows + 1];
            int p = 0;
            for (int i = 0; i < block.Rows; i++)
            {
                _starts[i] = p;
                int n = bytes[p..].IndexOf((byte)10);
                p = n == -1 ? bytes.Length + 1 : p + n + 1;
            }
            _starts[block.Rows] = p;
            _current = block;
        }

        internal SavedRecord Read(long row)
        {
            if (row < 1 || row > source.Rows) throw new ArgumentOutOfRangeException(nameof(row));
            if (_last.Number == row) return _last;
            if (row < _current.First || row > _current.Last)
                Load(source._blocks[source._blocks.LowerBound(b => b.Last < row)]);
            int i = checked((int)(row - _current.First));
            return _last = SavedRecord.Parse(row, _file, _current.Line + i, _data.AsSpan(_starts[i], _starts[i + 1] - _starts[i] - 1),
                source.Mode, _current.Issue);
        }

        // Borrowed until the next read on this cursor. Await the write before
        // loading another block to avoid a payload allocation for every row.
        internal ReadOnlyMemory<byte> ExportRow(long row)
        {
            if (row < _current.First || row > _current.Last)
                Load(source._blocks[source._blocks.LowerBound(b => b.Last < row)]);
            if (_current.Issue != RecordIssue.None) throw new IOException("Incomplete or oversized record.");
            int i = checked((int)(row - _current.First));
            return _data.AsMemory(_starts[i], _starts[i + 1] - _starts[i]);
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

        public void Dispose() => _stream?.Dispose();
    }
}

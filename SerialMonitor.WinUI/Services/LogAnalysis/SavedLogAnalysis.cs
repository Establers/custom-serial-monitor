using SerialMonitor.Core.Protocols;
using SerialMonitor.WinUI.Models;

namespace SerialMonitor.WinUI.Services.LogAnalysis;

internal sealed class SavedLogAnalysis(SavedLog log) : IDisposable
{
    internal SavedLog Source => log;
    internal RecordedRules Rules { get; private set; } = new([]);
    internal RecordedPackets? Packets { get; private set; }
    internal bool Complete { get; private set; }
    internal long Excluded { get; private set; }
    internal long FirstExcluded { get; private set; }
    internal long Checked { get; private set; }
    internal long IndexSize => log.IndexBytes + Rules.Results.Sum(r => r.Rows.Size) + (Packets?.Size ?? 0);
    private readonly MatchedRows _boundaries = new();
    private readonly MatchedRows _transmits = new();

    internal void Build(LogRule[] rules, ProtocolKind? protocol, Action<ScanProgress> progress, CancellationToken token)
    {
        if (Source.Rows != 0) throw new InvalidOperationException();
        Rules = new(rules);
        Packets = protocol is { } kind ? new(kind) : null;
        long segment = 0;
        try
        {
            Source.Build(record =>
            {
                if (BreakBefore(record))
                {
                    _boundaries.Add(record.Number);
                    Packets?.Break();
                    segment++;
                }
                if (record.Issue != RecordIssue.None)
                {
                    if (Excluded++ == 0) FirstExcluded = record.Number;
                    return;
                }
                if (record.IsData) Checked++;
                if (record.Line?.Direction == LogDirection.Tx) _transmits.Add(record.Number);
                Rules.Process(record, segment);
                Packets?.Process(record, token);
            }, done => progress(new(done, log.Length, log.Rows, Rules.Events, Packets?.Count ?? 0)), token);
            token.ThrowIfCancellationRequested();
            Rules.Finish();
            Packets?.Finish();
            Complete = true;
        }
        finally
        {
            _transmits.Finish();
            _boundaries.Finish();
            if (!Complete)
            {
                Rules.Dispose();
                Rules = new([]);
                Packets?.Dispose();
                Packets = null;
            }
        }
    }

    private bool BreakBefore(SavedRecord record) => record.BreaksStream ||
        record.LineNumber == 1 && !Source.Files[record.File].Continues ||
        record.Number == Source.Mode.From || record.Number - 1 == Source.Mode.Through;

    internal long PreviousTx(long row)
    {
        long rank = _transmits.Rank(row);
        if (rank == 0) return 0;
        long tx = _transmits.Page(rank - 1, 1)[0];
        return _boundaries.Rank(tx + 1) == _boundaries.Rank(row + 1) ? tx : 0;
    }

    internal void Recheck(LogRule[] rules, Action<long> progress, CancellationToken token)
    {
        var updated = new RecordedRules(rules);
        try
        {
            long segment = 0;
            using var cursor = Source.OpenCursor();
            cursor.Scan(record =>
            {
                if (BreakBefore(record)) segment++;
                updated.Process(record, segment);
            }, token, progress);
            updated.Finish();
            token.ThrowIfCancellationRequested();
        }
        catch { updated.Dispose(); throw; }
        Rules.Dispose();
        Rules = updated;
    }

    internal void Decode(ProtocolKind? protocol, Action<long> progress, CancellationToken token)
    {
        RecordedPackets? updated = null;
        if (protocol is { } kind)
        {
            updated = new(kind);
            try
            {
                using var cursor = Source.OpenCursor();
                cursor.Scan(record =>
                {
                    if (BreakBefore(record)) updated.Break();
                    if (record.Issue == RecordIssue.None) updated.Process(record, token);
                }, token, progress);
                updated.Finish();
                token.ThrowIfCancellationRequested();
            }
            catch { updated.Dispose(); throw; }
        }
        Packets?.Dispose();
        Packets = updated;
    }

    internal MatchedRows Search(string term, bool matchCase, MatchedRows? within, Action<long> progress, CancellationToken token,
        bool markers = false)
    {
        var hits = new MatchedRows();
        try
        {
            using var cursor = Source.OpenCursor();
            var comparison = matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            cursor.Scan(record =>
            {
                if ((markers ? record.Line?.Direction == LogDirection.Mark :
                        record.Body.Contains(term, comparison) || record.Line?.DirectionText.Contains(term, comparison) == true) &&
                    (within is null || within.Contains(record.Number))) hits.Add(record.Number);
            }, token, progress);
            hits.Finish();
            return hits;
        }
        catch { hits.Dispose(); throw; }
    }

    internal void Export(string destination, MatchedRows? selection, Action<long> progress, CancellationToken token)
    {
        using var reservation = LogPathReservation.Acquire(destination);
        var path = reservation.FullPath;
        if (Source.Files.Any(f => string.Equals(f.Path, path, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Source log cannot be replaced.");
        var temp = Path.Combine(Path.GetDirectoryName(path)!, $".analysis-{Guid.NewGuid():N}.tmp");
        try
        {
            using var cursor = Source.OpenCursor();
            long count = selection?.Count ?? Source.Rows;
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024))
            {
                for (long offset = 0; offset < count; offset += 4096)
                {
                    int take = (int)Math.Min(4096, count - offset);
                    var page = selection?.Page(offset, take);
                    for (int i = 0; i < take; i++)
                    {
                        token.ThrowIfCancellationRequested();
                        cursor.CopyRow(page?[i] ?? offset + i + 1, file);
                    }
                    progress(offset + take);
                }
            }
            token.ThrowIfCancellationRequested();
            File.Move(temp, path, overwrite: false);
        }
        finally { File.Delete(temp); }
    }

    public void Dispose()
    {
        _transmits.Dispose();
        _boundaries.Dispose();
        Rules.Dispose();
        Packets?.Dispose();
        Source.Dispose();
    }
}

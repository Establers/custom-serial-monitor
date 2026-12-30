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
    internal long IndexSize => log.IndexBytes + Rules.Results.Sum(r => r.Rows.Size) + (Packets?.Size ?? 0) +
        (Complete ? _boundaries.Size + _transmits.Size : 0);
    private readonly MatchedRows _boundaries = new(log.Storage);
    private readonly MatchedRows _transmits = new(log.Storage);

    internal void Build(LogRule[] rules, ProtocolKind? protocol, Action<ScanProgress> progress, CancellationToken token)
    {
        if (Source.Rows != 0) throw new InvalidOperationException();
        Rules = new(rules, log.Storage, token);
        Packets = protocol is { } kind ? new(kind, log.Storage) : null;
        long segment = 0;
        long excluded = 0, examined = 0, firstExcluded = 0;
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
                    if (excluded++ == 0) firstExcluded = record.Number;
                    return;
                }
                if (record.IsData) examined++;
                if (record.Line?.Direction == LogDirection.Tx) _transmits.Add(record.Number);
                Rules.Process(record, segment, token);
                Packets?.Process(record, token);
            }, done =>
            {
                // Only the already indexed prefix can be exposed on failure.
                Checked = examined;
                Excluded = excluded;
                FirstExcluded = firstExcluded;
                progress(new(done, log.Length, log.Rows, Rules.Events, Packets?.Count ?? 0));
            }, token);
            token.ThrowIfCancellationRequested();
            Rules.Finish(token);
            Packets?.Finish();
            _transmits.Finish();
            _boundaries.Finish();
            token.ThrowIfCancellationRequested();
            Complete = true;
        }
        finally
        {
            if (!Complete) DiscardResults();
        }
    }

    internal void DiscardResults()
    {
        Complete = false;
        _transmits.Dispose();
        _boundaries.Dispose();
        Rules.Dispose();
        Rules = new([]);
        Packets?.Dispose();
        Packets = null;
    }

    private bool BreakBefore(SavedRecord record) => record.BreaksStream ||
        record.LineNumber == 1 && !Source.Files[record.File].Continues ||
        record.Number == Source.Mode.From || record.Number - 1 == Source.Mode.Through;

    internal long PreviousTx(long row)
    {
        if (!Complete || row <= 1 || row > Source.Rows) return 0;
        long rank = _transmits.Rank(row);
        if (rank == 0) return 0;
        long tx = _transmits.Page(rank - 1, 1)[0];
        return _boundaries.Rank(tx + 1) == _boundaries.Rank(row + 1) ? tx : 0;
    }

    internal RecordedRules PrepareRules(LogRule[] rules, Action<long> progress, CancellationToken token)
    {
        var updated = new RecordedRules(rules, log.Storage, token);
        try
        {
            long segment = 0;
            using var cursor = Source.OpenCursor(token);
            cursor.Scan(record =>
            {
                if (BreakBefore(record)) segment++;
                updated.Process(record, segment, token);
            }, token, progress);
            updated.Finish(token);
            token.ThrowIfCancellationRequested();
            return updated;
        }
        catch { updated.Dispose(); throw; }
    }

    internal RecordedPackets? PreparePackets(ProtocolKind? protocol, Action<long> progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        RecordedPackets? updated = null;
        if (protocol is { } kind)
        {
            updated = new(kind, log.Storage);
            try
            {
                using var cursor = Source.OpenCursor(token);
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
        return updated;
    }

    // Only the owner can publish a prepared index. Keep the old one valid
    // until the new page is ready, then retire it away from the UI thread.
    internal RecordedRules ReplaceRules(RecordedRules updated)
    {
        var old = Rules;
        Rules = updated;
        return old;
    }

    internal RecordedPackets? ReplacePackets(RecordedPackets? updated)
    {
        var old = Packets;
        Packets = updated;
        return old;
    }

    internal MatchedRows Search(string term, bool matchCase, MatchedRows? within, Action<long> progress, CancellationToken token,
        bool markers = false)
    {
        var hits = new MatchedRows(log.Storage);
        try
        {
            using var cursor = Source.OpenCursor(token);
            var filter = within == null ? null : new MatchedRows.Membership(within);
            var comparison = matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            cursor.Scan(record =>
            {
                if (filter != null && !filter.Contains(record.Number)) return;
                if (markers ? record.Line?.Direction == LogDirection.Mark :
                        record.Body.Contains(term, comparison) || record.Line?.DirectionText.Contains(term, comparison) == true)
                    hits.Add(record.Number);
            }, token, progress);
            token.ThrowIfCancellationRequested();
            hits.Finish();
            token.ThrowIfCancellationRequested();
            return hits;
        }
        catch { hits.Dispose(); throw; }
    }

    internal async Task ExportAsync(string destination, MatchedRows? selection, Action<long> progress, CancellationToken token)
    {
        using var reservation = LogPathReservation.Acquire(destination);
        var path = reservation.FullPath;
        if (Source.Files.Any(f => string.Equals(f.Path, path, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Source log cannot be replaced.");
        var temp = Path.Combine(Path.GetDirectoryName(path)!, $".analysis-{Guid.NewGuid():N}.tmp");
        bool created = false;
        try
        {
            token.ThrowIfCancellationRequested();
            using var cursor = Source.OpenCursor(token);
            long count = selection?.Count ?? Source.Rows;
            await using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                created = true;
                for (long offset = 0; offset < count; offset += 4096)
                {
                    int take = (int)Math.Min(4096, count - offset);
                    var page = selection?.Page(offset, take);
                    for (int i = 0; i < take; i++)
                    {
                        token.ThrowIfCancellationRequested();
                        await file.WriteAsync(cursor.ExportRow(page?[i] ?? offset + i + 1), token).ConfigureAwait(false);
                    }
                    progress(offset + take);
                }
                await file.FlushAsync(token).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            File.Move(temp, path, overwrite: false);
            created = false;
        }
        finally { if (created) File.Delete(temp); }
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

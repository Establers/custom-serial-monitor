using System.Text.Json;
using SerialMonitor.Core.Automation;
using SerialMonitor.WinUI.Models;

namespace SerialMonitor.WinUI.Services;

// One immutable page set per tab. New events cannot move rows between pages.
internal sealed class AutomationEventStatistics
{
    internal sealed record Status(string State, string ActiveMode, int PendingInput, long DroppedInput, long RuleErrors);
    private sealed record Query(string? Name, string? Port, string? Mode, int? LastMinutes);
    private sealed record PageSet(string Id, long? SessionGeneration, Query Filter, Status Status, DateTimeOffset TakenAt,
        EventStatistics.Snapshot Source, EventStatistics.Row[] Rows);
    private PageSet? _current, _shared;
    private int _reading;

    internal object Read(EventStatistics statistics, Status status, JsonElement args, DateTimeOffset now, CancellationToken token)
    {
        if (Interlocked.Exchange(ref _reading, 1) != 0)
            throw new AutomationException("busy", "Another event statistics query is running.");
        try
        {
            token.ThrowIfCancellationRequested();
            long? generation = args.TryGetProperty("sessionGeneration", out var bound) ? bound.GetInt64() : null;
            var filter = new Query(args.String("name")?.Trim(), generation.HasValue ? null : args.String("port")?.Trim(), args.String("mode"),
                args.TryGetProperty("lastMinutes", out var minutes) ? minutes.GetInt32() : null);
            PageSet page;
            if (args.String("snapshotId") is { } id)
            {
                if ((generation.HasValue ? _shared : _current) is not { } previous || previous.Id != id ||
                    previous.SessionGeneration != generation || previous.Source.Generation != statistics.ResetGeneration)
                    throw new AutomationException("snapshot_expired", "Statistics were reset or queried again. Start at offset 0.");
                if (filter != new Query(null, null, null, null) && filter != previous.Filter)
                    throw new AutomationException("invalid_argument", "Keep the same filters or omit them with snapshotId.");
                page = previous;
            }
            else
            {
                var source = filter.LastMinutes is { } duration
                    ? statistics.ReadWindow(now.AddMinutes(-duration), now, token, generation.HasValue)
                    : generation.HasValue ? statistics.ReadSession() : statistics.Read(-1)!;
                if (generation.HasValue && !string.Equals(source.Port, args.String("port"), StringComparison.OrdinalIgnoreCase))
                    throw new AutomationException("session_mismatch", "The statistics source changed.");
                var rows = source.Rows.Where(row =>
                    (filter.Mode is null || Mode(row.Rule) == filter.Mode) &&
                    (filter.Port is null || string.Equals(filter.Port, row.Rule.Port, StringComparison.OrdinalIgnoreCase)) &&
                    (filter.Name is null || string.Equals(filter.Name, row.Rule.Name, StringComparison.OrdinalIgnoreCase)))
                    .OrderByDescending(r => r.Latest).ThenByDescending(r => r.Count)
                    .ThenBy(r => r.Rule.Port, StringComparer.Ordinal).ThenBy(r => r.Rule.Name, StringComparer.Ordinal).ToArray();
                page = new(Guid.NewGuid().ToString("N"), generation, filter, status, now, source, rows);
            }
            var result = Page(page, args, token);
            if (generation.HasValue) _shared = page;
            else _current = page;
            return result;
        }
        finally { Volatile.Write(ref _reading, 0); }
    }

    private static object Page(PageSet page, JsonElement args, CancellationToken token)
    {
        var offset = args.Integer("offset", 0);
        if (offset > page.Rows.Length) throw new AutomationException("invalid_argument", "Offset exceeds the number of groups.");
        var rows = new List<object>();
        var bytes = 0;
        foreach (var row in page.Rows.Skip(offset).Take(args.Integer("limit", 100)))
        {
            token.ThrowIfCancellationRequested();
            var key = row.Rule;
            if (key.Name.Length > 512 || key.Keyword.Length > 16_384)
                throw new AutomationException("definition_too_large", "Event rule exceeds automation limits. Narrow the query.");
            var item = new
            {
                key.Port, key.Name, key.Keyword, mode = Mode(key), key.Regex, key.CaseSensitive,
                direction = key.Direction switch { EventMatchDirection.Both => "both", EventMatchDirection.TxOnly => "tx", _ => "rx" },
                rxSource = key.Direction switch
                {
                    EventMatchDirection.DeviceRx => "device",
                    EventMatchDirection.ExternalTx => "external",
                    _ => null
                },
                row.Count, row.First, row.Latest, hasInterval = row.Average.HasValue,
                minIntervalMs = row.Minimum?.TotalMilliseconds, avgIntervalMs = row.Average?.TotalMilliseconds,
                maxIntervalMs = row.Maximum?.TotalMilliseconds
            };
            bytes += JsonSerializer.SerializeToUtf8Bytes(item, AutomationJson.Options).Length;
            if (bytes > 128 * 1024 && rows.Count > 0) break;
            rows.Add(item);
        }
        var nextOffset = offset + rows.Count;
        var source = page.Source;
        return new
        {
            snapshotId = page.Id, page.SessionGeneration, page.TakenAt, page.Filter, page.Status, source.StartedAt, source.AutoReconnects,
            source.Total, source.Ungrouped, source.HistoryTruncated,
            partial = source.HistoryTruncated || source.Ungrouped > 0 || page.Status.DroppedInput > 0 || page.Status.RuleErrors > 0,
            matchedTotal = page.Rows.Sum(r => r.Count), totalCount = page.Rows.Length,
            rows, offset, nextOffset, hasMore = nextOffset < page.Rows.Length
        };
    }

    private static string Mode(EventStatistics.RuleKey rule) => rule.Mode == LogRuleMatchMode.Hex ? "hex" : "terminal";
}

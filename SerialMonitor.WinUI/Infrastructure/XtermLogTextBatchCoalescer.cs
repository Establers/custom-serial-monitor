using SerialMonitor.WinUI.ViewModels;

namespace SerialMonitor.WinUI.Infrastructure;

internal static class XtermLogTextBatchCoalescer
{
    public static LogTextBatch[] Coalesce(
        IEnumerable<LogTextBatch> batches,
        int maxLineCount,
        int maxCharacterCount)
    {
        ArgumentNullException.ThrowIfNull(batches);
        if (maxLineCount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxLineCount));
        }

        if (maxCharacterCount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxCharacterCount));
        }

        var result = new List<LogTextBatch>();
        var parts = new List<LogTextBatch>();
        var characters = 0;
        var lineCount = 0;
        var trimCharacterCount = 0;
        long endDisplayedLineCount = 0;
        long? firstRetainedLineId = null;

        void Flush()
        {
            if (parts.Count == 1)
            {
                result.Add(parts[0]);
            }
            else if (parts.Count > 1)
            {
                var text = string.Create(characters, parts, static (destination, entries) =>
                {
                    foreach (var entry in entries)
                    {
                        entry.AppendedText.AsSpan().CopyTo(destination);
                        destination = destination[entry.AppendedText.Length..];
                    }
                });
                result.Add(new LogTextBatch(text, trimCharacterCount, lineCount, endDisplayedLineCount, firstRetainedLineId));
            }
            parts.Clear();
            characters = lineCount = trimCharacterCount = 0;
            firstRetainedLineId = null;
        }

        foreach (var batch in batches)
        {
            ArgumentNullException.ThrowIfNull(batch);
            if (parts.Count > 0 &&
                ((long)lineCount + batch.LineCount > maxLineCount ||
                 (long)characters + batch.AppendedText.Length > maxCharacterCount ||
                 batch.IsPrefixTrimOnly || lineCount == 0))
                Flush();

            parts.Add(batch);
            characters += batch.AppendedText.Length;
            lineCount += batch.LineCount;
            trimCharacterCount += batch.TrimCharacterCount;
            endDisplayedLineCount = batch.EndDisplayedLineCount;
            firstRetainedLineId = batch.FirstRetainedLineId ?? firstRetainedLineId;
        }

        Flush();

        return result.ToArray();
    }
}

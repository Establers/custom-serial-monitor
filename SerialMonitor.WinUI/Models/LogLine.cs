using System.Globalization;
using System.Runtime.CompilerServices;
using SerialMonitor.WinUI.Infrastructure;

namespace SerialMonitor.WinUI.Models;

public enum LogDirection
{
    Rx,
    Tx,
    Mark,
    System
}

// EndOffset is exclusive and relative to the raw bytes of this segment.
internal readonly record struct HexRead(int EndOffset, DateTimeOffset ReceivedAt);

public sealed class LogLine
{
    private static long _streamCounter;
    internal static long NewStreamId() => Interlocked.Increment(ref _streamCounter);
    public bool IsExternalInput { get; private set; }
    public HexBoundaryRisk BoundaryRisk { get; private init; }
    internal long RxStreamId { get; private set; }
    internal RuleReceipt? Receipt { get; private set; }
    // Two bits per indexed engine (unknown / miss / hit). No matcher,
    // prefix or mutable rule state is shared between workers.
    internal long RegexVerdicts;

    // Assigned by the producer before publication. Device and bridge both
    // display as RX, but never share a parser or a partial rule match.
    internal LogLine OnStream(long streamId, RuleReceipt? receipt = null, bool external = false)
    {
        IsExternalInput = external;
        RxStreamId = streamId;
        Receipt = receipt;
        return this;
    }

    public LogLine(
        DateTimeOffset timestamp,
        LogDirection direction,
        string text,
        byte[]? rawBytes = null,
        long? sequenceNumber = null,
        bool isPartialRxSegment = false,
        bool isPartialRxTerminator = false,
        string? displayText = null,
        LogRuleMatchMode contentMode = LogRuleMatchMode.Terminal,
        string? fileText = null,
        bool isRxStreamBoundary = false)
    {
        Timestamp = timestamp;
        Direction = direction;
        Text = text;
        DisplayText = displayText ?? text;
        FileText = fileText ?? DisplayText;
        RawBytes = rawBytes;
        SequenceNumber = sequenceNumber;
        IsPartialRxSegment = isPartialRxSegment;
        IsPartialRxTerminator = isPartialRxTerminator;
        IsRxStreamBoundary = isRxStreamBoundary;
        ContentMode = contentMode;
    }

    public DateTimeOffset Timestamp { get; }

    public LogDirection Direction { get; }

    public string Text { get; }

    // Text remains the decoded payload used by Terminal rules and searches.
    // DisplayText is the presentation captured when the line was created
    // (for example, byte-exact HEX while the RX view is in HEX mode).
    public string DisplayText { get; }

    // Only the pipeline factory can vouch for an exact rendering of RawBytes.
    // ContentMode alone also covers imported or transformed display strings.
    internal bool HasExactHexDisplay { get; private init; }

    // Most packets fit in one read and need only the normal log timestamp.
    internal HexRead[]? HexReads { get; init; }
    internal long HexReadStorageBytes => HexReads is null ? 0 : 24L + HexReads.LongLength * Unsafe.SizeOf<HexRead>();

    internal static LogLine HexSegment(string decoded, byte[] bytes, long sequence, DateTimeOffset? timestamp,
        HexRead[]? reads = null, HexBoundaryRisk boundaryRisk = HexBoundaryRisk.None) =>
        new(timestamp ?? DateTimeOffset.Now, LogDirection.Rx, decoded, bytes, sequence,
            isPartialRxSegment: true, displayText: HexFormatter.Format(bytes), contentMode: LogRuleMatchMode.Hex)
        {
            HasExactHexDisplay = true,
            HexReads = reads,
            BoundaryRisk = boundaryRisk
        };

    // File output can retain the complete payload while the UI shows a preview.
    public string FileText { get; }

    public string Message => Text;

    public byte[]? RawBytes { get; }

    public long? SequenceNumber { get; }

    public bool IsPartialRxSegment { get; }

    public bool IsPartialRxTerminator { get; }

    // A disconnect, mode switch or missing input ends display continuity but
    // is not an actual newline on which a completed-line regex may fire.
    public bool IsRxStreamBoundary { get; }

    // Captures the mode used when this line was created. Rule activation is
    // based on the app's current mode, not this historical value.
    public LogRuleMatchMode ContentMode { get; }

    public string DirectionText => Direction switch
    {
        LogDirection.Tx => "TX >",
        LogDirection.Rx when IsExternalInput => "EXT RX <",
        LogDirection.Rx => "RX <",
        LogDirection.Mark => "MARK >",
        _ => "SYS"
    };

    public string Formatted =>
        $"[{FormatTimestamp(TimestampDisplayFormat.DateTimeMilliseconds)}] {DirectionText} {DisplayText}";

    public string FileFormatted =>
        $"[{FormatTimestamp(TimestampDisplayFormat.DateTimeMilliseconds)}] {DirectionText} {FileText}";

    public string Format(TimestampDisplayFormat timestampFormat) =>
        $"[{FormatTimestamp(timestampFormat)}] {DirectionText} {DisplayText}";

    public string FormatTimestamp(TimestampDisplayFormat timestampFormat) =>
        Timestamp.LocalDateTime.ToString(GetTimestampFormatPattern(timestampFormat), CultureInfo.InvariantCulture);

    public static string GetTimestampFormatPattern(TimestampDisplayFormat timestampFormat) => timestampFormat switch
    {
        TimestampDisplayFormat.DateTimeSeconds => "yyyy-MM-dd HH:mm:ss",
        TimestampDisplayFormat.MonthDayTimeMilliseconds => "MM-dd HH:mm:ss.fff",
        TimestampDisplayFormat.MonthDayTimeSeconds => "MM-dd HH:mm:ss",
        TimestampDisplayFormat.ShortDateTimeMilliseconds => "yy-MM-dd HH:mm:ss.fff",
        TimestampDisplayFormat.ShortDateTimeSeconds => "yy-MM-dd HH:mm:ss",
        TimestampDisplayFormat.SlashDateTimeMilliseconds => "yyyy/MM/dd HH:mm:ss.fff",
        TimestampDisplayFormat.SlashDateTimeSeconds => "yyyy/MM/dd HH:mm:ss",
        TimestampDisplayFormat.SlashMonthDayTimeMilliseconds => "MM/dd HH:mm:ss.fff",
        TimestampDisplayFormat.SlashMonthDayTimeSeconds => "MM/dd HH:mm:ss",
        TimestampDisplayFormat.TimeMilliseconds => "HH:mm:ss.fff",
        TimestampDisplayFormat.TimeSeconds => "HH:mm:ss",
        _ => "yyyy-MM-dd HH:mm:ss.fff"
    };

    public static LogLine Rx(
        string text,
        byte[]? rawBytes = null,
        long? sequenceNumber = null,
        bool isPartialRxSegment = false,
        string? displayText = null,
        LogRuleMatchMode contentMode = LogRuleMatchMode.Terminal,
        string? fileText = null,
        DateTimeOffset? timestamp = null) =>
        new(
            timestamp ?? DateTimeOffset.Now,
            LogDirection.Rx,
            text,
            rawBytes,
            sequenceNumber,
            isPartialRxSegment: isPartialRxSegment,
            displayText: displayText,
            contentMode: contentMode,
            fileText: fileText);

    public static LogLine RxPartialTerminator(long? sequenceNumber = null, DateTimeOffset? timestamp = null) =>
        new(timestamp ?? DateTimeOffset.Now, LogDirection.Rx, string.Empty, null, sequenceNumber, isPartialRxTerminator: true);

    public static LogLine RxStreamBoundary(long? sequenceNumber = null, DateTimeOffset? timestamp = null) =>
        new(timestamp ?? DateTimeOffset.Now, LogDirection.Rx, string.Empty, null, sequenceNumber,
            isPartialRxTerminator: true, isRxStreamBoundary: true);

    public static LogLine Tx(
        string text,
        byte[]? rawBytes = null,
        long? sequenceNumber = null,
        LogRuleMatchMode contentMode = LogRuleMatchMode.Terminal) =>
        new(DateTimeOffset.Now, LogDirection.Tx, text, rawBytes, sequenceNumber, contentMode: contentMode);

    public static LogLine Mark(string text) => new(DateTimeOffset.Now, LogDirection.Mark, text);

    public static LogLine System(string text) => new(DateTimeOffset.Now, LogDirection.System, text);
}

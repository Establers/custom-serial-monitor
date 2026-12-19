using System.Diagnostics;
using System.Threading.Channels;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;

namespace SerialMonitor.WinUI.Tests;

public sealed class HexBinaryReceiveTests
{
    private const LogRuleMatchMode Hex = LogRuleMatchMode.Hex;

    [Theory]
    [InlineData(RxEncodingMode.Utf8, "EC82ACFF", "사?")]
    [InlineData(RxEncodingMode.Hex, "EC82ACFF", "사?")]
    [InlineData(RxEncodingMode.Cp949, "B0A1B0", "가?")]
    [InlineData(RxEncodingMode.Ascii, "0041FF", "\0A?")]
    public async Task BinaryRxKeepsBothRepresentationsWithoutDecodeWarnings(
        RxEncodingMode encoding, string hex, string expectedText)
    {
        var token = TestContext.Current.CancellationToken;
        var source = Channel.CreateBounded<ReceivedByteChunk>(1);
        var pipeline = new LogPipeline(new EncodingDecoder(), new LineParser());
        var errors = new List<string>();
        pipeline.Error += (_, error) => errors.Add(error);
        pipeline.ConfigureRxDisplay(RxDisplayMode.Hex, 10);
        var bytes = Convert.FromHexString(hex);
        Assert.True(source.Writer.TryWrite(ReceivedByteChunk.Capture(bytes)));
        source.Writer.Complete();
        await pipeline.StartAsync(source.Reader, new SerialSettings { Encoding = encoding }, token);
        await pipeline.DrainAsync(token);

        var line = await pipeline.Logs.ReadAsync(token);
        Assert.Equal(bytes, line.RawBytes);
        Assert.Equal(expectedText, line.Text);
        Assert.Equal(HexFormatter.Format(bytes), line.DisplayText);
        Assert.Equal(line.DisplayText, line.FileText);
        Assert.Empty(errors);
        Assert.Equal(0, pipeline.DecodeErrorCount);
    }

    [Fact]
    public async Task SwitchingToHexDoesNotMaskOrInflateTerminalErrors()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var source = Channel.CreateBounded<ReceivedByteChunk>(2);
        var pipeline = new LogPipeline(new EncodingDecoder(), new LineParser());
        await pipeline.StartAsync(source.Reader, new SerialSettings(), token);
        try
        {
            await source.Writer.WriteAsync(ReceivedByteChunk.Capture([0xFF, 0x0A]), token);
            Assert.Equal("?", (await pipeline.Logs.ReadAsync(token)).Text);
            Assert.Equal(1, pipeline.DecodeErrorCount);
            pipeline.ConfigureRxDisplay(RxDisplayMode.Hex, 10);
            await source.Writer.WriteAsync(new ReceivedByteChunk([0xFF, 0x0A], Stopwatch.GetTimestamp(), true), token);
            Assert.Equal("FF 0A", (await pipeline.Logs.ReadAsync(token)).DisplayText);
            Assert.True((await pipeline.Logs.ReadAsync(token)).IsPartialRxTerminator);
            Assert.Equal(1, pipeline.DecodeErrorCount);
            pipeline.ConfigureRxDisplay(RxDisplayMode.Terminal, 10);
            await source.Writer.WriteAsync(ReceivedByteChunk.Capture([0xFF, 0x0A]), token);
            Assert.Equal("?", (await pipeline.Logs.ReadAsync(token)).Text);
            Assert.Equal(2, pipeline.DecodeErrorCount);
        }
        finally
        {
            source.Writer.TryComplete();
            await pipeline.DrainAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ManyRulesDoNotCopyThePayloadToCheckAContinuation(bool includeMatches)
    {
        var events = new StreamingEventRuleMatcher();
        var highlights = new StreamingHighlightRuleMatcher();
        var bytes = new byte[65_536];
        var patterns = Enumerable.Range(0, 32).Select(i => $"DE AD BE {i:X2}").ToArray();
        if (includeMatches)
            for (var i = 0; i < patterns.Length; i++)
                new byte[] { 0xDE, 0xAD, 0xBE, (byte)i }.CopyTo(bytes, 8 * i);
        var rules = patterns.Select(p => LogRuleMatcher.Compile(new EventRule { Keyword = p, Mode = Hex })).ToArray();
        var colors = patterns.Select(p => LogRuleMatcher.Compile(new HighlightRule { Keyword = p, Mode = Hex })).ToArray();
        var line = LogLine.Rx("", bytes, isPartialRxSegment: true, displayText: HexFormatter.Format(bytes), contentMode: Hex);

        int Evaluate()
        {
            events.BeginLine(line, rules, Hex);
            var hits = 0;
            foreach (var rule in rules)
                if (events.IsMatch(line, rule, Hex, out _, out _)) hits++;
            if (highlights.Evaluate(line, colors, Hex).Rule is not null) hits++;
            return hits;
        }

        Evaluate();
        Evaluate();
        var before = GC.GetAllocatedBytesForCurrentThread();
        var matches = Evaluate();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(includeMatches ? 33 : 0, matches);
        // Identical suffixes and a single receive timestamp need no new
        // storage per rule once both matchers have warmed up.
        Assert.InRange(allocated, 0, 1024);
    }

    [Fact]
    public void RepeatedMatchPreviewsAllocateOnlyTheShortResult()
    {
        var input = Enumerable.Range(0, 128).Select(i => (byte)i).ToArray();
        Assert.Equal("(none)", LogRuleMatcher.FormatBytesPreview(null));
        Assert.Equal("00 ...", LogRuleMatcher.FormatBytesPreview(input, 0));
        Assert.Equal("00 01 02 03", LogRuleMatcher.FormatBytesPreview(input[..4]));
        var expected = LogRuleMatcher.FormatBytesPreview(input);
        Assert.Equal("00 01 02 03 04 05 06 07 08 09 0A 0B 0C 0D 0E 0F ...", expected);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100; i++) _ = LogRuleMatcher.FormatBytesPreview(input);
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 16 * 1024);
    }

    [Fact]
    public void LongPatternSplitOverThreeSegmentsPreservesEvidenceAndReadTimes()
    {
        var pattern = Enumerable.Range(0, 1025).Select(i => (byte)(i % 251)).ToArray();
        var keyword = Convert.ToHexString(pattern);
        var rule = LogRuleMatcher.Compile(new EventRule { Keyword = keyword, Mode = Hex });
        var colors = new[] { LogRuleMatcher.Compile(new HighlightRule { Keyword = keyword, Mode = Hex }) };
        var events = new StreamingEventRuleMatcher();
        var highlights = new StreamingHighlightRuleMatcher();
        var samples = new List<(DateTimeOffset Timestamp, int Count)>();
        var start = DateTimeOffset.UnixEpoch;
        var first = LogLine.HexSegment("", [0xFF, .. pattern[..300]], 1, start);
        var second = LogLine.HexSegment("", pattern[300..800], 2, start);
        foreach (var line in new[] { first, second })
        {
            events.BeginLine(line, rule, Hex);
            Assert.False(events.IsMatch(line, rule, Hex, out _, out _, samples));
            Assert.Null(highlights.Evaluate(line, colors, Hex).Rule);
        }

        var last = LogLine.HexSegment("", [.. pattern[800..], .. pattern], 3, start,
            [new(100, start), new(225, start.AddMilliseconds(1)), new(1250, start.AddMilliseconds(3))]);
        events.BeginLine(last, rule, Hex);
        Assert.True(events.IsMatch(last, rule, Hex, out var evidence, out _, samples));
        Assert.Equal((start.AddMilliseconds(1), 1), samples[0]);
        Assert.Equal((start.AddMilliseconds(3), 1), samples[1]);
        Assert.Equal(2, samples.Count);
        Assert.EndsWith(HexFormatter.Format(pattern) + " " + HexFormatter.Format(pattern), evidence.DisplayText);
        var hit = highlights.Evaluate(last, colors, Hex);
        Assert.Same(colors[0], hit.Rule);
        Assert.Equal(pattern[..800], hit.HexMatchPrefix);
        Assert.Equal(pattern[..800], hit.HexHiddenPrefix);
    }
}

using SerialMonitor.WinUI.Infrastructure;

namespace SerialMonitor.WinUI.Tests;

public sealed class XtermAppendChunkTests
{
    private const string Marker = "\u001b]779;42\a";

    [Theory]
    [InlineData(1999, true, 1)]
    [InlineData(2000, true, 1)]
    [InlineData(2000, false, 1)]
    [InlineData(2001, true, 2)]
    [InlineData(2001, false, 2)]
    public void RetentionTravelsWithTheLastDataRow(int rows, bool newline, int expectedWrites)
    {
        var text = string.Concat(Enumerable.Repeat("row\r\n", rows));
        if (!newline) text = text[..^2];
        var chunks = XtermAppendChunk.Split(text, 42, 2000, 256 * 1024).ToArray();

        Assert.Equal(expectedWrites, chunks.Length);
        Assert.Equal(text + Marker, string.Concat(chunks.Select(chunk => chunk.Text)));
        Assert.Equal(rows, chunks.Sum(chunk => chunk.LineCount));
        Assert.All(chunks, chunk => Assert.InRange(chunk.LineCount, 1, 2000));
    }

    [Fact]
    public void LastRowReservesRoomForTheMarkerWithinTheCharacterLimit()
    {
        var text = "A\nBC\n";
        var limit = text.Length + Marker.Length;
        Assert.Equal(new XtermAppendChunk(text + Marker, 2), Assert.Single(XtermAppendChunk.Split(text, 42, 10, limit)));
        Assert.Equal([new("A\n", 1), new("BC\n" + Marker, 1)],
            XtermAppendChunk.Split(text, 42, 10, limit - 1).ToArray());
    }

    [Fact]
    public void StandaloneMarkerDoesNotCountAsData()
    {
        Assert.Equal(new XtermAppendChunk(Marker, 0), Assert.Single(XtermAppendChunk.Split("", 42, 10, 100)));
        Assert.Empty(XtermAppendChunk.Split("", null, 10, 100));
        var line = new string('x', 100);
        Assert.Equal([new(line, 1), new(Marker, 0)], XtermAppendChunk.Split(line, 42, 10, 100).ToArray());
    }
}

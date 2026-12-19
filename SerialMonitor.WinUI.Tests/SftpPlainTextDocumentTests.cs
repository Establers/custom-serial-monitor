using System.Text;
using SerialMonitor.Ssh;

namespace SerialMonitor.WinUI.Tests;

public sealed class SftpPlainTextDocumentTests
{
    [Fact]
    public void WindowsCoverRequestedRowsIncludingTheLastEmptyLine()
    {
        var source = string.Concat(Enumerable.Range(0, 10000).Select(i => $"\tline {i} 한글 😀\n"));
        var document = new PlainTextDocument(source, true, true);
        Assert.Equal(10001, document.Rows);
        foreach (var top in new[] { 0, 1, 48, 49, 5000, 9961, 9999, 10000 })
        {
            var view = document.Around(top, 40);
            Assert.InRange(view.Text.Length, 1, 4096);
            Assert.Equal(document.Start(view.Row), view.Start);
            Assert.InRange(document.Start(top), view.Start, view.End);
            Assert.InRange(document.Start(Math.Min(top + 39, 10000)), view.Start, view.End);
            Assert.Equal(source.Substring(view.Start, view.Text.Length).Replace('\n', '\r'), view.Text);
        }
        Assert.Equal(source, document.Snapshot());
        Assert.False(document.Dirty);
    }

    [Fact]
    public void EditAtWindowBoundaryAndWholeDocumentReplacementUndoAcrossSave()
    {
        var source = string.Concat(Enumerable.Repeat("same\n", 20000));
        var doc = new PlainTextDocument(source, true, false);
        var view = doc.Around(9700, 42);
        var insert = doc.Difference(view, view.Text + "\r😊", view.End, view.End);
        doc.Apply(insert);
        Assert.Equal(source.Insert(view.End, "\n😊"), doc.Snapshot());
        doc.Saved();
        var next = doc.Around(1200, 40);
        doc.Apply(doc.Difference(next, "replacement", 0, doc.Length));
        Assert.Equal("replacement", doc.Snapshot());
        Assert.Equal(1, doc.Rows);
        doc.Step(false);
        Assert.False(doc.Dirty);
        Assert.Equal(insert.Inverse, doc.Step(false));
        Assert.Equal(source, doc.Snapshot());
        Assert.True(doc.Dirty);
        Assert.Equal(insert, doc.Step(true));
        Assert.False(doc.Dirty);
        doc.Apply(new(0, "same", ""));
        Assert.Null(doc.Step(true));
        Assert.Equal(1, doc.Start(1));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public void ByteLimitIncludesHiddenRowsBomAndNewlines(bool crlf, bool bom)
    {
        var source = string.Concat(Enumerable.Repeat("한글\t😀\n", 4000));
        var fileBytes = Encoding.UTF8.GetByteCount(source) + (crlf ? 4000 : 0) + (bom ? 3 : 0);
        var doc = new PlainTextDocument(source, crlf, bom);
        var edit = new PlainTextDocument.Change(doc.Start(50), "", new string('x', RemoteTextFile.MaxBytes - fileBytes - 1));
        Assert.True(doc.Fits(edit));
        Assert.False(doc.Fits(edit with { Inserted = edit.Inserted + "x" }));
        doc.Apply(edit);
        doc.Saved();
        Assert.False(doc.Fits(new(0, "", "글")));
        Assert.False(doc.Dirty);
        doc.Step(false);
        Assert.True(doc.Fits(edit));
        Assert.Equal(source, doc.Snapshot());
    }

    [Fact]
    public void CompositionAndEmojiDifferencesKeepWholeSurrogates()
    {
        var doc = new PlainTextDocument("😀ㄱ", false, false);
        foreach (var text in new[] { "😀그", "😀글", "😃글" })
        {
            var edit = doc.Difference(doc.Around(0, 1), text, doc.Length, doc.Length);
            Assert.True(new UTF8Encoding(false, true).GetByteCount(edit.Inserted) > 0);
            doc.Apply(edit);
            Assert.Equal(text, doc.Snapshot());
        }
        Assert.Equal("😃", doc.Step(false)!.Value.Removed);
    }
}

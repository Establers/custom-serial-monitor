using System.Text;
using SerialMonitor.Ssh;

namespace SerialMonitor.Core.Tests;

public sealed partial class SshSessionTests
{
    private static RemoteTextFile OpenEditorBytes(string hex, bool paged = false, long page = 0)
    {
        var bytes = Convert.FromHexString(hex);
        var entry = new RemoteEntry("test", "/test", false, true, paged ? RemoteTextFile.MaxBytes : bytes.Length);
        return new RemoteTextFile(entry, 0, 0, bytes, page);
    }

    [Theory]
    [InlineData("616263", 65001, "abc")]
    [InlineData("C2A3", 65001, "£")] // valid as CP949 too, UTF-8 wins
    [InlineData("C7D1B1DB0D0A8141", 949, "한글\n갂")] // standard EUC-KR plus a CP949 extension
    [InlineData("FFFE5CD50D000A003DD800DE", 1200, "한\n😀")]
    [InlineData("FEFFD55C000D000AD83DDE00", 1201, "한\n😀")]
    public void EditorDecodesAndRestoresOriginalBytes(string hex, int codePage, string expected)
    {
        var file = OpenEditorBytes(hex);
        Assert.Equal(codePage, file.CodePage);
        Assert.Equal(expected, file.Text);
        Assert.Equal(codePage is 1200 or 1201, file.Bom);
        Assert.Equal(Convert.FromHexString(hex), file.Encode(file.Text));
    }

    [Theory]
    [InlineData("a\r\nb\nc", "\n")]
    [InlineData("a\r\nb\nc\r\n", "\r\n")]
    [InlineData("a\nb\r\nc\n", "\n")]
    [InlineData("a\rb\nc", "\n")]
    [InlineData("a\rb\rc", "\r\n")]
    [InlineData("a\r\nb\rc\n", "\r\n")]
    public void EditorUsesOneLineEndingLikeVsCode(string raw, string expected)
    {
        var file = OpenEditorBytes(Convert.ToHexString(Encoding.UTF8.GetBytes(raw)));
        Assert.Equal(expected, file.NewLine);
        Assert.Equal(raw.ReplaceLineEndings("\n"), file.Text);
        Assert.Equal(Encoding.UTF8.GetBytes(raw.ReplaceLineEndings(expected)), file.Encode(file.Text));
    }

    [Theory]
    [InlineData("", "SSH-2.0-OpenSSH_for_Windows_9.5", "\r\n")]
    [InlineData("a", "SSH-2.0-OpenSSH_for_Windows_9.5", "\r\n")]
    [InlineData("a\n", "SSH-2.0-OpenSSH_for_Windows_9.5", "\n")]
    [InlineData("a", "SSH-2.0-OpenSSH_9.2p1 Debian", "\n")]
    [InlineData("a\r\n", "SSH-2.0-OpenSSH_9.2p1 Debian", "\r\n")]
    [InlineData("", null, "\n")]
    public void ServerDefaultAppliesOnlyWithoutLineBreaks(string raw, string? serverVersion, string expected)
    {
        var bytes = Encoding.UTF8.GetBytes(raw);
        var entry = new RemoteEntry("test", "/test", false, true, bytes.Length);
        var file = new RemoteTextFile(entry, 0, 0, bytes, serverVersion: serverVersion);
        Assert.Equal(expected, file.NewLine);
        Assert.Equal(Encoding.UTF8.GetBytes("x" + expected + "y"), file.Encode("x\ny"));
    }

    [Theory]
    [InlineData("EFBBBF0A0D0A", "EFBBBF0A0A", "EFBBBF0D0A0D0A")]
    [InlineData("C7D10AB1DB0D0A", "C7D10AB1DB0A", "C7D10D0AB1DB0D0A")]
    [InlineData("FFFE61000D000A0062000A00", "FFFE61000A0062000A00", "FFFE61000D000A0062000D000A00")]
    [InlineData("FEFF0061000A0062000D000A", "FEFF0061000A0062000A", "FEFF0061000D000A0062000D000A")]
    public void ChangingEolPreservesEncodingAndBom(string hex, string lf, string crlf)
    {
        var file = OpenEditorBytes(hex);
        Assert.Equal(Convert.FromHexString(lf), file.Encode(file.Text));
        Assert.Equal(Convert.FromHexString(crlf), file.Encode(file.Text, crlf: true));
    }

    [Fact]
    public void SizeLimitCountsEverySelectedLineEnding()
    {
        var file = OpenEditorBytes("0D0A0A0D0A");
        var fits = new string('x', RemoteTextFile.MaxBytes - 7) + "\n\n\n";
        Assert.Equal(RemoteTextFile.MaxBytes - 1, file.Encode(fits).Length);
        Assert.Equal(RemoteTextError.TooLarge, Assert.Throws<RemoteTextException>(() => file.Encode(fits + "x")).Reason);
        Assert.Equal(RemoteTextFile.MaxBytes - 3, file.Encode(fits + "x", crlf: false).Length);
    }

    [Fact(Skip = Skip, SkipUnless = nameof(Loopback))]
    public async Task MixedFilesStayUntouchedUntilEditedAndEolOnlySavesCheckForConflicts()
    {
        using var ssh = await SshSession.ConnectAsync(Target, Setting("PASSWORD"), Store, Accept, 80, 24, Token);
        using var files = await ssh.OpenFilesAsync(Token);
        var folder = Directory.CreateDirectory(Path.Combine(Setting("ROOT"), "files", "mixed-lines"));
        var path = Path.Combine(folder.FullName, "sample.ini");
        var source = "\uFEFFone\r\n둘\nthree";
        await File.WriteAllTextAsync(path, source, Token);
        var entry = Assert.Single((await files.ListAsync("/mixed-lines", Token)).Entries);
        var file = await files.ReadTextAsync(entry, Token);
        Assert.Equal("\n", file.NewLine);
        Assert.Same(file, await files.SaveTextAsync(file, file.Text, Token));
        Assert.Equal(Encoding.UTF8.GetBytes(source), await File.ReadAllBytesAsync(path, Token));
        var edited = await files.SaveTextAsync(file, "one\n새 줄\n둘\nTHREE", Token);
        Assert.Equal("\uFEFFone\n새 줄\n둘\nTHREE"u8.ToArray(), await File.ReadAllBytesAsync(path, Token));
        var converted = await files.SaveTextAsync(edited, edited.Text, Token, crlf: true);
        Assert.Equal("\r\n", converted.NewLine);
        Assert.Equal("\uFEFFone\r\n새 줄\r\n둘\r\nTHREE"u8.ToArray(), await File.ReadAllBytesAsync(path, Token));
        await File.AppendAllTextAsync(path, "!", Token);
        await Assert.ThrowsAsync<RemoteEditConflictException>(() =>
            files.SaveTextAsync(converted, converted.Text, Token, crlf: false));
        Assert.Equal("\uFEFFone\r\n새 줄\r\n둘\r\nTHREE!"u8.ToArray(), await File.ReadAllBytesAsync(path, Token));
        Assert.Single(folder.GetFiles());
    }

    [Fact(Skip = Skip, SkipUnless = nameof(Loopback))]
    public async Task EditorConfirmsASlowSaveWhileVerificationKeepsProgressing()
    {
        using var ssh = await SshSession.ConnectAsync(Target, Setting("PASSWORD"), Store, Accept, 80, 24, Token);
        using var files = await ssh.OpenFilesAsync(Token);
        var dir = Directory.CreateDirectory(Path.Combine(Setting("ROOT"), "files", "editor-slow"));
        var path = Path.Combine(dir.FullName, "device.txt");
        await File.WriteAllTextAsync(path, "old", Token);
        var file = await files.ReadTextAsync(Assert.Single((await files.ListAsync("/editor-slow", Token)).Entries), Token);
        var text = new string('x', 7 * 1024 * 1024);
        var saved = await files.SaveTextAsync(file, text, Token);
        Assert.Equal(text, saved.Text);
        Assert.Equal(text, await File.ReadAllTextAsync(path, Token));
    }

    [Fact(Skip = Skip, SkipUnless = nameof(Loopback))]
    public async Task ManualEncodingKeepsTheDraftAndConflictProtectionAcrossConversion()
    {
        using var ssh = await SshSession.ConnectAsync(Target, Setting("PASSWORD"), Store, Accept, 80, 24, Token);
        using var files = await ssh.OpenFilesAsync(Token);
        var dir = Directory.CreateDirectory(Path.Combine(Setting("ROOT"), "files", "editor-select"));
        var path = Path.Combine(dir.FullName, "board.txt");
        var raw = Convert.FromHexString("C2A30D0A");
        await File.WriteAllBytesAsync(path, raw, Token);
        var file = await files.ReadTextAsync(Assert.Single((await files.ListAsync("/editor-select", Token)).Entries), Token);
        Assert.Equal("£\n", file.Text);
        var korean = await files.ReloadTextAsync(file, Token, RemoteTextEncoding.Korean);
        Assert.Equal("짙\n", korean.Text);
        Assert.Equal(korean.Text, (await files.ReloadTextAsync(korean, Token)).Text);
        Assert.Equal(file.Text, (await files.ReloadTextAsync(korean, Token, RemoteTextEncoding.Auto)).Text);
        Assert.Equal(raw, await File.ReadAllBytesAsync(path, Token));
        var utf8 = await files.SaveTextAsync(korean, korean.Text, Token, target: RemoteTextEncoding.Utf8Bom);
        Assert.Equal("\uFEFF짙\r\n"u8.ToArray(), await File.ReadAllBytesAsync(path, Token));
        Assert.True(utf8.Bom);
        Assert.Equal(RemoteTextError.BomMismatch, (await Assert.ThrowsAsync<RemoteTextException>(() =>
            files.ReloadTextAsync(utf8, Token, RemoteTextEncoding.Korean))).Reason);
        var noBom = await files.SaveTextAsync(utf8, utf8.Text, Token, target: RemoteTextEncoding.Utf8);
        Assert.False(noBom.Bom);
        Assert.Equal("짙\r\n"u8.ToArray(), await File.ReadAllBytesAsync(path, Token));
        var error = await Assert.ThrowsAsync<RemoteTextException>(() =>
            files.SaveTextAsync(noBom, "😀", Token, target: RemoteTextEncoding.Korean));
        Assert.Equal(RemoteTextError.Unrepresentable, error.Reason);
        Assert.Equal("짙\r\n"u8.ToArray(), await File.ReadAllBytesAsync(path, Token));
        var again = await files.SaveTextAsync(noBom, noBom.Text, Token, target: RemoteTextEncoding.Korean);
        Assert.Equal(raw, await File.ReadAllBytesAsync(path, Token));
        await File.WriteAllTextAsync(path, "other", Token);
        await Assert.ThrowsAsync<RemoteEditConflictException>(() =>
            files.SaveTextAsync(again, again.Text, Token, target: RemoteTextEncoding.Utf16Be));
        Assert.Equal("other", await File.ReadAllTextAsync(path, Token));
        Assert.Single(dir.GetFiles());
    }

    [Theory]
    [InlineData(RemoteTextEncoding.Japanese, "日本")]
    [InlineData(RemoteTextEncoding.Gbk, "汉字")]
    [InlineData(RemoteTextEncoding.Big5, "中文")]
    [InlineData(RemoteTextEncoding.Western, "café")]
    [InlineData(RemoteTextEncoding.Utf16Le, "한글😺")]
    [InlineData(RemoteTextEncoding.Utf16Be, "한글😺")]
    public void ManualEncodingRoundTripsAndChecksTargetSize(RemoteTextEncoding format, string sample)
    {
        var text = sample + "\r\n";
        var raw = format.Codec(bom: false).GetBytes(text);
        var file = new RemoteTextFile(new RemoteEntry("file", "/file", false, true, raw.Length), 0, 0, raw, encoding: format);
        Assert.Equal(sample + "\n", file.Text);
        Assert.False(file.Bom);
        Assert.Equal(raw, file.Encode(file.Text));
        var tooLarge = new string('a', RemoteTextFile.MaxBytes / 2);
        Assert.Equal(RemoteTextError.TooLarge, Assert.Throws<RemoteTextException>(() =>
            file.Encode(tooLarge, target: RemoteTextEncoding.Utf16Le)).Reason);
        Assert.Equal(tooLarge.Length, file.Encode(tooLarge, target: RemoteTextEncoding.Utf8).Length);
    }

    [Fact(Skip = Skip, SkipUnless = nameof(Loopback))]
    public async Task EditorEolPreferenceWorksWithoutRewritingAnEmptyFile()
    {
        using var ssh = await SshSession.ConnectAsync(Target, Setting("PASSWORD"), Store, Accept, 80, 24, Token);
        using var files = await ssh.OpenFilesAsync(Token);
        var folder = Directory.CreateDirectory(Path.Combine(Setting("ROOT"), "files", "empty-eol"));
        var path = Path.Combine(folder.FullName, "empty.txt");
        await File.WriteAllTextAsync(path, "", Token);
        var entry = Assert.Single((await files.ListAsync("/empty-eol", Token)).Entries);
        var file = await files.ReadTextAsync(entry, Token);
        Assert.Equal("\n", file.NewLine);
        var picked = await files.SaveTextAsync(file, "", Token, crlf: true);
        Assert.Equal("\r\n", picked.NewLine);
        Assert.Equal(entry, picked.Entry);
        Assert.Equal(0, new FileInfo(path).Length);
        await files.SaveTextAsync(picked, "one\ntwo", Token);
        Assert.Equal("one\r\ntwo"u8.ToArray(), await File.ReadAllBytesAsync(path, Token));
    }

    [Theory]
    [InlineData("FF")] // the .NET CP949 provider otherwise maps this to a private-use character
    [InlineData("EFBBBFC7D1")] // UTF-8 BOM must not fall back to CP949
    [InlineData("FFFE00D8")] // unpaired high surrogate
    [InlineData("FEFF41")] // truncated UTF-16 code unit
    [InlineData("FFFE000041000000")] // UTF-32 LE starts with the UTF-16 LE BOM
    public void EditorRejectsMalformedOrUnsupportedEncodings(string hex) =>
        Assert.Equal(RemoteTextError.UnsupportedEncoding,
            Assert.Throws<RemoteTextException>(() => OpenEditorBytes(hex)).Reason);

    [Fact]
    public void EditorPagesNeverSwitchEncodingOrStripContentAtALaterBoundary()
    {
        Assert.Equal(RemoteTextError.PagedEncoding,
            Assert.Throws<RemoteTextException>(() => OpenEditorBytes("FFFE4100", paged: true)).Reason);
        Assert.Equal(RemoteTextError.PagedEncoding,
            Assert.Throws<RemoteTextException>(() => OpenEditorBytes("C7D1", paged: true, page: 1)).Reason);
        Assert.Equal("\uFEFFa", OpenEditorBytes("EFBBBF61", paged: true, page: 1).Text);
    }

    [Theory]
    [InlineData("C7D10D0A", 1)]
    [InlineData("FFFE0D000A00", 2)]
    [InlineData("FEFF000D000A", 2)]
    public void EditorCapIncludesEncodedLineEndingsAndBom(string hex, int width)
    {
        var file = OpenEditorBytes(hex);
        var fitting = new string('가', RemoteTextFile.MaxBytes / 2 - width * 2) + "\n" + (width == 1 ? "a" : "");
        Assert.Equal(RemoteTextFile.MaxBytes - width, file.Encode(fitting).Length);
        Assert.Equal(RemoteTextError.TooLarge,
            Assert.Throws<RemoteTextException>(() => file.Encode(fitting + "x")).Reason);
    }

    [Fact(Skip = Skip, SkipUnless = nameof(Loopback))]
    public async Task EditorSavesCp949WithoutReplacingUnrepresentableCharacters()
    {
        using var ssh = await SshSession.ConnectAsync(Target, Setting("PASSWORD"), Store, Accept, 80, 24, Token);
        using var files = await ssh.OpenFilesAsync(Token);
        var folder = Directory.CreateDirectory(Path.Combine(Setting("ROOT"), "files", "editor-cp949"));
        var path = Path.Combine(folder.FullName, "device.ini");
        var original = Convert.FromHexString("C7D1B1DB0D0A"); // 한글 followed by CRLF
        await File.WriteAllBytesAsync(path, original, Token);
        var entry = Assert.Single((await files.ListAsync("/editor-cp949", Token)).Entries);
        var opened = await files.ReadTextAsync(entry, Token);
        Assert.Equal(949, opened.CodePage);
        Assert.Equal("한글\n", opened.Text);
        foreach (var invalid in new[] { "보드😀", "\uF8F7", "\u20A9" })
        {
            var error = await Assert.ThrowsAsync<RemoteTextException>(() => files.SaveTextAsync(opened, invalid, Token));
            Assert.Equal(RemoteTextError.Unrepresentable, error.Reason);
            Assert.Equal(original, await File.ReadAllBytesAsync(path, Token));
        }
        var ascii = await files.SaveTextAsync(opened, "test", Token);
        Assert.Equal(949, ascii.CodePage);
        var saved = await files.SaveTextAsync(ascii, opened.Text + "갂", Token);
        Assert.Equal(Convert.FromHexString("C7D1B1DB0D0A8141"), await File.ReadAllBytesAsync(path, Token));
        Assert.Equal(saved.Text, (await files.ReloadTextAsync(saved, Token)).Text);
        await Assert.ThrowsAsync<RemoteEditConflictException>(() => files.SaveTextAsync(ascii, "stale", Token));
        Assert.Single(folder.GetFiles());
    }

    [Fact(Skip = Skip, SkipUnless = nameof(Loopback))]
    public async Task EditorReportsSpecialPermissionsSeparatelyFromTheFileFormat()
    {
        using var ssh = await SshSession.ConnectAsync(Target, Setting("PASSWORD"), Store, Accept, 80, 24, Token);
        using var files = await ssh.OpenFilesAsync(Token);
        var folder = Directory.CreateDirectory(Path.Combine(Setting("ROOT"), "files", "permissions"));
        await File.WriteAllTextAsync(Path.Combine(folder.FullName, "special"), "text", Token);
        var entry = (await files.ListAsync("/permissions", Token)).Entries.Single(x => x.Name == "special");
        Assert.Equal(RemoteTextError.SpecialPermissions,
            (await Assert.ThrowsAsync<RemoteTextException>(() => files.ReadTextAsync(entry, Token))).Reason);
    }

    [Fact(Skip = Skip, SkipUnless = nameof(Loopback))]
    public async Task EditorOpensFilesAtTheByteLimitReadOnlyAndReevaluatesOnReload()
    {
        using var ssh = await SshSession.ConnectAsync(Target, Setting("PASSWORD"), Store, Accept, 80, 24, Token);
        using var files = await ssh.OpenFilesAsync(Token);
        var folder = Directory.CreateDirectory(Path.Combine(Setting("ROOT"), "files", "editor-view"));
        var path = Path.Combine(folder.FullName, "board.ini");
        var exact = "\uFEFF한\r\n" + new string('x', RemoteTextFile.MaxBytes - 8);
        await File.WriteAllTextAsync(path, exact, Token);
        var entry = Assert.Single((await files.ListAsync("/editor-view", Token)).Entries);
        Assert.Equal(8 * 1024 * 1024, RemoteTextFile.MaxBytes);
        Assert.Equal(RemoteTextFile.MaxBytes, entry.Length);
        var preview = await files.ReadTextAsync(entry, Token);
        Assert.True(preview.IsReadOnly);
        Assert.True(preview.Bom);
        Assert.Equal(4, preview.PageCount);
        Assert.StartsWith("한\n", preview.Text);
        await Assert.ThrowsAsync<InvalidOperationException>(() => files.SaveTextAsync(preview, "short", Token));
        Assert.Equal(Encoding.UTF8.GetBytes(exact), await File.ReadAllBytesAsync(path, Token));

        await File.WriteAllTextAsync(path, "\uFEFFsmall\r\n", Token);
        var editable = await files.ReloadTextAsync(preview, Token);
        Assert.False(editable.IsReadOnly);
        var normalized = "한\n" + exact[4..];
        Assert.Equal(RemoteTextError.TooLarge,
            (await Assert.ThrowsAsync<RemoteTextException>(() => files.SaveTextAsync(editable, normalized, Token))).Reason);
        Assert.Equal("\uFEFFsmall\r\n", Encoding.UTF8.GetString(await File.ReadAllBytesAsync(path, Token)));
        var saved = await files.SaveTextAsync(editable, normalized[..^1], Token);
        Assert.Equal(RemoteTextFile.MaxBytes - 1, saved.Entry.Length);
        Assert.False(saved.IsReadOnly);
        Assert.Equal(Encoding.UTF8.GetBytes(exact[..^1]), await File.ReadAllBytesAsync(path, Token));
        var reopened = await files.ReloadTextAsync(saved, Token);
        Assert.Equal(1, reopened.PageCount);
        Assert.Equal(saved.Text, reopened.Text);
        await File.AppendAllTextAsync(path, "xx", Token);
        var larger = await files.ReloadTextAsync(saved, Token);
        Assert.True(larger.IsReadOnly);
        Assert.EndsWith("xx", (await files.ReadTextPageAsync(larger, larger.PageCount - 1, Token)).Text);
        Assert.Single(folder.GetFiles());
    }

    [Theory]
    [InlineData("한글")]
    [InlineData("😀")]
    [InlineData("\r\n")]
    [InlineData("line\n한글")]
    public async Task TextPagesKeepMultibyteCharactersAndLineEndingsTogether(string marker)
    {
        var text = new string('a', RemoteTextPages.PageBytes - 1) + marker;
        text += new string('b', RemoteTextFile.MaxBytes - Encoding.UTF8.GetByteCount(text));
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(text));
        var utf8 = new UTF8Encoding(false, true);
        var offset = 0;
        for (long page = 0; page < RemoteTextPages.Count(input.Length); page++)
        {
            var bytes = await RemoteTextPages.ReadAsync(input, input.Length, page, Token);
            var part = utf8.GetString(bytes.Span);
            Assert.False(part.EndsWith('\r'));
            Assert.Equal(text.AsSpan(offset, part.Length), part.AsSpan());
            offset += part.Length;
        }
        Assert.Equal(text.Length, offset);
    }

    [Fact(Skip = Skip, SkipUnless = nameof(Loopback))]
    public async Task ReadOnlyPagesReachTheEndAndRejectStaleSelections()
    {
        using var ssh = await SshSession.ConnectAsync(Target, Setting("PASSWORD"), Store, Accept, 80, 24, Token);
        using var files = await ssh.OpenFilesAsync(Token);
        var folder = Directory.CreateDirectory(Path.Combine(Setting("ROOT"), "files", "editor-pages"));
        var path = Path.Combine(folder.FullName, "device.log");
        var source = new string('x', RemoteTextFile.MaxBytes + 1) + "한글\nlast";
        await File.WriteAllTextAsync(path, source, Token);
        var file = await files.ReadTextAsync(Assert.Single((await files.ListAsync("/editor-pages", Token)).Entries), Token);
        Assert.Equal(5, file.PageCount);
        Assert.True(file.IsReadOnly);
        var last = await files.ReadTextPageAsync(file, file.PageCount - 1, Token);
        Assert.Equal(file.PageCount - 1, last.PageIndex);
        Assert.EndsWith("한글\nlast", last.Text);
        Assert.Equal(file.Text, (await files.ReadTextPageAsync(last, 0, Token)).Text);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => files.ReadTextPageAsync(last, file.PageCount, Token));
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(Token);
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => files.ReadTextPageAsync(last, 0, cancelled.Token));
        await File.AppendAllTextAsync(path, "new", Token);
        await Assert.ThrowsAnyAsync<IOException>(() => files.ReadTextPageAsync(last, 0, Token));
        var updated = await files.ReloadTextAsync(last, Token);
        Assert.EndsWith("lastnew", updated.Text);
        await File.WriteAllTextAsync(path, "small", Token);
        var shrunk = await files.ReloadTextAsync(updated, Token);
        Assert.Equal(0, shrunk.PageIndex);
        Assert.False(shrunk.IsReadOnly);
        Assert.Equal("small", shrunk.Text);
        Assert.Single(folder.GetFiles());
    }

    [Theory(Skip = Skip, SkipUnless = nameof(Loopback))]
    [InlineData("before", "editor-before")]
    [InlineData("after", "editor-publish")]
    public async Task EditorCancellationRespectsTheRenameBoundary(string stage, string directory)
    {
        using var ssh = await SshSession.ConnectAsync(Target, Setting("PASSWORD"), Store, Accept, 80, 24, Token);
        using var files = await ssh.OpenFilesAsync(Token);
        var folder = Directory.CreateDirectory(Path.Combine(Setting("ROOT"), "files", directory));
        var path = Path.Combine(folder.FullName, stage);
        await File.WriteAllTextAsync(path, "old", Token);
        var entry = (await files.ListAsync("/" + directory, Token)).Entries.Single(x => x.Name == stage);
        var opened = await files.ReadTextAsync(entry, Token);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var signal = Path.Combine(Setting("ROOT"), stage);
        var saving = Task.Run(() => files.SaveTextAsync(opened, "NEW", stop.Token), Token);
        while (!saving.IsCompleted && !File.Exists(signal)) await Task.Delay(10, deadline.Token);
        Assert.True(File.Exists(signal));
        stop.Cancel();
        File.WriteAllText(signal + ".release", "");
        if (stage == "before")
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => saving);
            Assert.Equal("old", await File.ReadAllTextAsync(path, Token));
        }
        else
        {
            var saved = await saving.WaitAsync(deadline.Token);
            Assert.Equal("NEW", saved.Text);
            Assert.Equal(saved.Text, await File.ReadAllTextAsync(path, Token));
        }
        Assert.Empty(folder.GetFiles(".sm-*.part"));
    }

    [Theory(Skip = Skip, SkipUnless = nameof(Loopback))]
    [InlineData("mode")]
    [InlineData("owner")]
    [InlineData("group")]
    [InlineData("missing")]
    [InlineData("reply")]
    [InlineData("changed")]
    [InlineData("timeout")]
    public async Task EditorDoesNotConfirmUnverifiedReplacement(string name)
    {
        using var ssh = await SshSession.ConnectAsync(Target, Setting("PASSWORD"), Store, Accept, 80, 24, Token);
        using var files = await ssh.OpenFilesAsync(Token);
        var folder = Directory.CreateDirectory(Path.Combine(Setting("ROOT"), "files", "editor-publish"));
        var path = Path.Combine(folder.FullName, name);
        await File.WriteAllTextAsync(path, "old", Token);
        var entry = (await files.ListAsync("/editor-publish", Token)).Entries.Single(x => x.Name == name);
        var opened = await files.ReadTextAsync(entry, Token);
        await Assert.ThrowsAsync<RemoteSaveUnconfirmedException>(() =>
            files.SaveTextAsync(opened, "NEW", Token).WaitAsync(TimeSpan.FromSeconds(10), Token));
        if (name == "missing") Assert.False(File.Exists(path));
        else Assert.Equal(name == "changed" ? "BAD" : "NEW", await File.ReadAllTextAsync(path, Token));
        if (name == "reply")
        {
            var confirmed = await files.SaveTextAsync(opened, "NEW", Token, recheck: true);
            Assert.Equal("NEW", confirmed.Text);
        }
        if (name is "changed" or "mode" or "owner" or "group")
            await Assert.ThrowsAsync<RemoteEditConflictException>(() =>
                files.SaveTextAsync(opened, "NEW", Token, recheck: true));
        Assert.Empty(folder.GetFiles(".sm-*.part"));
    }

    [Theory(Skip = Skip, SkipUnless = nameof(Loopback))]
    [InlineData("single", "\uFEFFa\r\nb\r\n", "one line", "\uFEFFone line")]
    [InlineData("empty", "a\r\nb\r\n", "", "")]
    [InlineData("leading", "ab\n", "\uFEFFpasted\n", "\uFEFFpasted\n")]
    public async Task EditorUndoRestoresOriginalBytesWhenSavedContentHidesTheFormat(
        string name, string source, string edit, string expectedBytes)
    {
        using var ssh = await SshSession.ConnectAsync(Target, Setting("PASSWORD"), Store, Accept, 80, 24, Token);
        using var files = await ssh.OpenFilesAsync(Token);
        var folder = Directory.CreateDirectory(Path.Combine(Setting("ROOT"), "files", name));
        var path = Path.Combine(folder.FullName, "config.ini");
        var original = Encoding.UTF8.GetBytes(source);
        await File.WriteAllBytesAsync(path, original, Token);
        var entry = Assert.Single((await files.ListAsync("/" + name, Token)).Entries);
        var opened = await files.ReadTextAsync(entry, Token);

        var saved = await files.SaveTextAsync(opened, edit, Token);
        Assert.Equal(Encoding.UTF8.GetBytes(expectedBytes), await File.ReadAllBytesAsync(path, Token));
        var restored = await files.SaveTextAsync(saved, opened.Text, Token);
        Assert.Equal(original, await File.ReadAllBytesAsync(path, Token));
        Assert.Equal(edit, saved.Text);
        Assert.Equal(opened.Bom, saved.Bom);
        Assert.Equal(opened.NewLine, saved.NewLine);
        Assert.Equal(opened.Text, restored.Text);
        Assert.Single(folder.GetFiles());
    }

    [Fact(Skip = Skip, SkipUnless = nameof(Loopback))]
    public async Task EditorReloadDetectsFormatAgainAndSaveChecksTheLatestVersion()
    {
        using var ssh = await SshSession.ConnectAsync(Target, Setting("PASSWORD"), Store, Accept, 80, 24, Token);
        using var files = await ssh.OpenFilesAsync(Token);
        var folder = Directory.CreateDirectory(Path.Combine(Setting("ROOT"), "files", "editor-reload"));
        var path = Path.Combine(folder.FullName, "device.conf");
        await File.WriteAllTextAsync(path, "before\r\n", Token);
        var entry = Assert.Single((await files.ListAsync("/editor-reload", Token)).Entries);
        var opened = await files.ReadTextAsync(entry, Token);
        var saved = await files.SaveTextAsync(opened, "\uFEFFedit", Token);
        Assert.False(saved.Bom);
        Assert.Equal("\r\n", saved.NewLine);
        Assert.Equal("\uFEFFedit", saved.Text);
        var reloaded = await files.ReloadTextAsync(saved, Token);
        Assert.True(reloaded.Bom);
        Assert.Equal("\n", reloaded.NewLine);
        Assert.Equal("edit", reloaded.Text);

        var time = File.GetLastWriteTimeUtc(path);
        var external = Encoding.UTF8.GetBytes("\uFEFFlate");
        await File.WriteAllBytesAsync(path, external, Token);
        File.SetLastWriteTimeUtc(path, time);
        await Assert.ThrowsAsync<RemoteEditConflictException>(() => files.SaveTextAsync(saved, opened.Text, Token));
        Assert.Equal(external, await File.ReadAllBytesAsync(path, Token));
        Assert.Single(folder.GetFiles());
    }

    [Fact(Skip = Skip, SkipUnless = nameof(Loopback))]
    public async Task EditorCanSaveTheOriginalBytesAgainWithoutExtraFiles()
    {
        using var ssh = await SshSession.ConnectAsync(Target, Setting("PASSWORD"), Store, Accept, 80, 24, Token);
        using var files = await ssh.OpenFilesAsync(Token);
        var folder = Directory.CreateDirectory(Path.Combine(Setting("ROOT"), "files", "editor"));
        var path = Path.Combine(folder.FullName, "config.ini");
        var original = Encoding.UTF8.GetBytes("\uFEFF[장치]\r\nspeed=1\r\n");
        await File.WriteAllBytesAsync(path, original, Token);
        var entry = Assert.Single((await files.ListAsync("/editor", Token)).Entries);
        var opened = await files.ReadTextAsync(entry, Token);
        Assert.Equal("[장치]\nspeed=1\n", opened.Text);
        Assert.True(opened.Bom);
        Assert.Equal("\r\n", opened.NewLine);
        var saved = await files.SaveTextAsync(opened, "[장치]\nspeed=2\n", Token);
        Assert.Equal(Encoding.UTF8.GetBytes("\uFEFF[장치]\r\nspeed=2\r\n"), await File.ReadAllBytesAsync(path, Token));
        var restored = await files.SaveTextAsync(saved, opened.Text, Token);
        Assert.Equal(original, await File.ReadAllBytesAsync(path, Token));
        await files.SaveTextAsync(restored, "no trailing newline", Token);
        Assert.Equal(Encoding.UTF8.GetBytes("\uFEFFno trailing newline"), await File.ReadAllBytesAsync(path, Token));
        Assert.Single(folder.GetFiles());
    }

    [Fact(Skip = Skip, SkipUnless = nameof(Loopback))]
    public async Task EditorRejectsSameSizeSameTimeChangesAndMissingFiles()
    {
        using var ssh = await SshSession.ConnectAsync(Target, Setting("PASSWORD"), Store, Accept, 80, 24, Token);
        using var files = await ssh.OpenFilesAsync(Token);
        var folder = Directory.CreateDirectory(Path.Combine(Setting("ROOT"), "files", "editor-conflict"));
        var path = Path.Combine(folder.FullName, "config.json");
        await File.WriteAllTextAsync(path, "old", Token);
        var opened = await files.ReadTextAsync(Assert.Single((await files.ListAsync("/editor-conflict", Token)).Entries), Token);
        Assert.False(await files.HasTextMetadataChangedAsync(opened, Token));
        Assert.True(opened.SameVersion(await files.ReloadTextAsync(opened, Token)));
        var time = File.GetLastWriteTimeUtc(path);
        await File.WriteAllTextAsync(path, "new", Token);
        File.SetLastWriteTimeUtc(path, time);
        Assert.False(await files.HasTextMetadataChangedAsync(opened, Token));
        await Assert.ThrowsAsync<RemoteEditConflictException>(() => files.SaveTextAsync(opened, "mine", Token));
        Assert.Equal("new", await File.ReadAllTextAsync(path, Token));
        Assert.Single(folder.GetFiles());
        var newer = await files.ReloadTextAsync(opened, Token);
        Assert.Equal("new", newer.Text);
        Assert.False(opened.SameVersion(newer));
        await File.AppendAllTextAsync(path, " content", Token);
        Assert.True(await files.HasTextMetadataChangedAsync(newer, Token));
        File.Delete(path);
        await Assert.ThrowsAsync<FileNotFoundException>(() => files.HasTextMetadataChangedAsync(newer, Token));
        await Assert.ThrowsAnyAsync<IOException>(() => files.SaveTextAsync(newer, "mine", Token));
        Assert.Empty(folder.GetFiles());
    }

    [Fact(Skip = Skip, SkipUnless = nameof(Loopback))]
    public async Task EditorDoesNotPublishOverALateWriterOrLeaveAPartialFile()
    {
        using var ssh = await SshSession.ConnectAsync(Target, Setting("PASSWORD"), Store, Accept, 80, 24, Token);
        using var files = await ssh.OpenFilesAsync(Token);
        var folder = Directory.CreateDirectory(Path.Combine(Setting("ROOT"), "files", "editor-race"));
        var path = Path.Combine(folder.FullName, "device.log");
        await File.WriteAllTextAsync(path, "\u001b[31mERROR\u001b[0m\n", Token);
        var opened = await files.ReadTextAsync(Assert.Single((await files.ListAsync("/editor-race", Token)).Entries), Token);
        Assert.Equal("\u001b[31mERROR\u001b[0m\n", opened.Text);
        await Assert.ThrowsAnyAsync<IOException>(() => files.SaveTextAsync(opened, "edited", Token));
        Assert.Equal("late writer", await File.ReadAllTextAsync(path, Token));
        Assert.Single(folder.GetFiles());
    }

    [Fact(Skip = Skip, SkipUnless = nameof(Loopback))]
    public async Task EditingDistinguishesBinaryUnsupportedEncodingAndOversizeData()
    {
        using var ssh = await SshSession.ConnectAsync(Target, Setting("PASSWORD"), Store, Accept, 80, 24, Token);
        using var files = await ssh.OpenFilesAsync(Token);
        var folder = Directory.CreateDirectory(Path.Combine(Setting("ROOT"), "files", "editor-bounds"));
        var path = Path.Combine(folder.FullName, "input.sh");
        async Task<RemoteTextFile> Open() =>
            await files.ReadTextAsync(Assert.Single((await files.ListAsync("/editor-bounds", Token)).Entries), Token);
        foreach (var (bytes, reason) in new (byte[], RemoteTextError)[]
        {
            ([0, 1], RemoteTextError.Binary),
            ([0xff, 0x81], RemoteTextError.UnsupportedEncoding),
            (new byte[RemoteTextFile.MaxBytes + 1], RemoteTextError.Binary)
        })
        {
            await File.WriteAllBytesAsync(path, bytes, Token);
            Assert.Equal(reason, (await Assert.ThrowsAsync<RemoteTextException>(Open)).Reason);
        }
        await File.WriteAllBytesAsync(path, [], Token);
        var empty = await Open();
        Assert.Equal(RemoteTextError.TooLarge, (await Assert.ThrowsAsync<RemoteTextException>(() =>
            files.SaveTextAsync(empty, new string('한', RemoteTextFile.MaxBytes / 3 + 1), Token))).Reason);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => files.SaveTextAsync(empty, "cancel", stop.Token));
        Assert.Single(folder.GetFiles());
        Assert.Equal(0, new FileInfo(path).Length);
        await files.SaveTextAsync(empty, "#!/bin/sh\necho 한글\n", Token);
        Assert.Equal("#!/bin/sh\necho 한글\n"u8.ToArray(), await File.ReadAllBytesAsync(path, Token));
    }
}

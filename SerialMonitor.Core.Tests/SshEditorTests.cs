using System.Text;
using SerialMonitor.Ssh;

namespace SerialMonitor.Core.Tests;

public sealed partial class SshSessionTests
{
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
        var time = File.GetLastWriteTimeUtc(path);
        await File.WriteAllTextAsync(path, "new", Token);
        File.SetLastWriteTimeUtc(path, time);
        await Assert.ThrowsAsync<RemoteEditConflictException>(() => files.SaveTextAsync(opened, "mine", Token));
        Assert.Equal("new", await File.ReadAllTextAsync(path, Token));
        Assert.Single(folder.GetFiles());
        var newer = await files.ReloadTextAsync(opened, Token);
        Assert.Equal("new", newer.Text);
        File.Delete(path);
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
    public async Task EditingRejectsBinaryInvalidUtf8MixedEndingsAndOversizeData()
    {
        using var ssh = await SshSession.ConnectAsync(Target, Setting("PASSWORD"), Store, Accept, 80, 24, Token);
        using var files = await ssh.OpenFilesAsync(Token);
        var folder = Directory.CreateDirectory(Path.Combine(Setting("ROOT"), "files", "editor-bounds"));
        var path = Path.Combine(folder.FullName, "input.sh");
        async Task<RemoteTextFile> Open() =>
            await files.ReadTextAsync(Assert.Single((await files.ListAsync("/editor-bounds", Token)).Entries), Token);
        foreach (byte[] bytes in new byte[][] { [0, 1], [0xff, 0x81], "a\r\nb\n"u8.ToArray(), new byte[1048577] })
        {
            await File.WriteAllBytesAsync(path, bytes, Token);
            await Assert.ThrowsAsync<InvalidDataException>(Open);
        }
        await File.WriteAllBytesAsync(path, [], Token);
        var empty = await Open();
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            files.SaveTextAsync(empty, new string('한', 400000), Token));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => files.SaveTextAsync(empty, "cancel", stop.Token));
        Assert.Single(folder.GetFiles());
        Assert.Equal(0, new FileInfo(path).Length);
        await files.SaveTextAsync(empty, "#!/bin/sh\necho 한글\n", Token);
        Assert.Equal("#!/bin/sh\necho 한글\n"u8.ToArray(), await File.ReadAllBytesAsync(path, Token));
    }
}

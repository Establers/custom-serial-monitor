using SerialMonitor.Ssh;

namespace SerialMonitor.Core.Tests;

public sealed partial class SshSessionTests
{
    [Fact]
    public async Task SshPreferencesAreSeparateAndBounded()
    {
        var initial = await Store.LoadPreferencesAsync(Token);
        Assert.False(initial.Reconnect);
        var saved = initial with { Font = "JetBrainsMono", Size = 18, Reconnect = true, Errors = "ERR,오류" };
        await Store.SavePreferencesAsync(saved, Token);
        Assert.Equal(saved, await Store.LoadPreferencesAsync(Token));
        Assert.Empty(await Store.FavoritesAsync(Token));
        Assert.Throws<ArgumentException>(() => { _ = Store.SavePreferencesAsync(saved with { RetrySeconds = 0 }, Token); });
        Assert.Throws<ArgumentException>(() => { _ = Store.SavePreferencesAsync(saved with { Size = 500 }, Token); });
    }

    [Fact(Skip = Skip, SkipUnless = nameof(Loopback))]
    public async Task AutomaticRetryRequiresOriginalVerifiedKey()
    {
        using var first = await SshSession.ConnectAsync(Target, Setting("PASSWORD"), Store, Accept, 80, 24, Token);
        using var next = await SshSession.ConnectAsync(Target, Setting("PASSWORD"), Store, Deny, 80, 24, Token, first.HostFingerprint);
        Assert.True(await Store.VerifyAsync(Target, "another key", Accept, Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SshSession.ConnectAsync(Target, Setting("PASSWORD"), Store, Accept, 80, 24, Token, first.HostFingerprint));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SshSession.ConnectAsync(Target, Setting("PASSWORD"), Store, Accept, 80, 24, Token, "another key"));
    }

    [Fact(Skip = Skip, SkipUnless = nameof(Loopback))]
    public async Task ReplacedDirectoryIsNotDeletedUsingOldSelection()
    {
        var token = Token;
        using var ssh = await SshSession.ConnectAsync(Target, Setting("PASSWORD"), Store, Accept, 80, 24, token);
        using var files = await ssh.OpenFilesAsync(token);
        var root = Directory.CreateDirectory(Path.Combine(Setting("ROOT"), "files", "stale-delete"));
        var logs = root.CreateSubdirectory("logs");
        logs.LastWriteTimeUtc = DateTime.UtcNow.AddMinutes(-5);
        var selected = Assert.Single((await files.ListAsync("/stale-delete", token)).Entries);
        logs.MoveTo(Path.Combine(root.FullName, "old"));
        var replacement = root.CreateSubdirectory("logs");
        var file = Path.Combine(replacement.FullName, "new.log");
        await File.WriteAllTextAsync(file, "keep", token);

        await Assert.ThrowsAsync<IOException>(() => files.DeleteTreeAsync(selected, token));
        Assert.Equal("keep", await File.ReadAllTextAsync(file, token));
        var fresh = (await files.ListAsync("/stale-delete", token)).Entries.Single(e => e.Name == "logs");
        await files.DeleteTreeAsync(fresh, token);
        Assert.False(File.Exists(file));
        Assert.True(Directory.Exists(logs.FullName));
    }

    [Fact(Skip = Skip, SkipUnless = nameof(Loopback))]
    public async Task UnrepresentableNamesNeverReportSuccessfulTreeCopyOrDownload()
    {
        var token = Token;
        using var ssh = await SshSession.ConnectAsync(Target, Setting("PASSWORD"), Store, Accept, 80, 24, token);
        using var files = await ssh.OpenFilesAsync(token);
        var root = Directory.CreateDirectory(Path.Combine(Setting("ROOT"), "files", "odd-names"));
        var source = root.CreateSubdirectory("source");
        root.CreateSubdirectory("dest");
        foreach (var name in new[] { "ok.txt", "\u3000" })
            await File.WriteAllTextAsync(Path.Combine(source.FullName, name), "content", token);
        var item = (await files.ListAsync("/odd-names", token)).Entries.Single(e => e.Name == "source");
        Assert.Single((await files.ListAsync(item.Path, token)).Entries);
        await Assert.ThrowsAsync<IOException>(() => files.DownloadTreeAsync([item], _root.FullName, SkipFile, (_, _) => { }, token));
        await Assert.ThrowsAsync<IOException>(() => files.PasteAsync(item, "/odd-names/dest", false, (_, _) => { }, token));
        Assert.False(Directory.Exists(Path.Combine(root.FullName, "dest", "source")));
    }

    [Fact(Skip = Skip, SkipUnless = nameof(Loopback))]
    public async Task NestedBatchPreservesEmptyFoldersAndCopiesMovesAndDeletesOnlySelectedTree()
    {
        var token = Token;
        using var ssh = await SshSession.ConnectAsync(Target, Setting("PASSWORD"), Store, Accept, 80, 24, token);
        using var files = await ssh.OpenFilesAsync(token);
        var source = _root.CreateSubdirectory("tree");
        source.CreateSubdirectory("nested/empty");
        await File.WriteAllTextAsync(Path.Combine(source.FullName, "nested", "one.txt"), "first", token);
        await File.WriteAllTextAsync(Path.Combine(source.FullName, "한글.txt"), "second", token);
        static void Report(string _, TransferProgress p) { }
        await files.CreateFolderAsync("/", "batch", token);
        await files.CreateFolderAsync("/batch", "dest", token);
        await Assert.ThrowsAsync<IOException>(() => files.CreateFolderAsync("/batch", "dest", token));
        var sent = await files.UploadTreeAsync(source.FullName, "/batch", SkipFile, Report, token);
        Assert.Equal(new TransferResult(5, 0), sent);
        var original = (await files.ListAsync("/batch", token)).Entries.Single(e => e.Name == "tree");
        Assert.NotEqual(default, original.ModifiedUtc);
        await Assert.ThrowsAsync<IOException>(() => files.PasteAsync(original, original.Path, false, Report, token));
        var skipExisting = await files.UploadTreeAsync(source.FullName, "/batch", SkipFile, Report, token);
        Assert.Equal(2, skipExisting.Skipped);
        await files.PasteAsync(original, "/batch/dest", false, Report, token);
        await Assert.ThrowsAsync<IOException>(() => files.PasteAsync(original, "/batch/dest", true, Report, token));
        var copy = Assert.Single((await files.ListAsync("/batch/dest", token)).Entries);
        var items = (await files.ListAsync(copy.Path, token)).Entries;
        var output = _root.CreateSubdirectory("download");
        var drop = await DragDownload.PrepareTreeAsync(files, items.ToArray(), Report, token);
        Assert.True(Directory.Exists(Path.Combine(drop.Folder, "nested", "empty")));
        Assert.True(await drop.ReleaseAsync());
        Assert.False(Directory.Exists(drop.Folder));

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => files.DownloadTreeAsync(items, output.FullName,
            SkipFile, (_, _) => cancel.Cancel(), cancel.Token));
        Assert.Empty(Directory.EnumerateFiles(output.FullName, "*.part", SearchOption.AllDirectories));
        var result = await files.DownloadTreeAsync(items, output.FullName, SkipFile, Report, token);
        Assert.Equal(new TransferResult(4, 0), result);
        Assert.True(Directory.Exists(Path.Combine(output.FullName, "nested", "empty")));
        Assert.Equal("first", await File.ReadAllTextAsync(Path.Combine(output.FullName, "nested", "one.txt"), token));
        Assert.Equal("second", await File.ReadAllTextAsync(Path.Combine(output.FullName, "한글.txt"), token));
        Assert.Equal(2, (await files.DownloadTreeAsync(items, output.FullName, SkipFile, Report, token)).Skipped);
        await Assert.ThrowsAsync<IOException>(() => files.DownloadTreeAsync([original, original with { Name = "TREE" }],
            output.FullName, SkipFile, Report, token));
        await files.DeleteTreeAsync(copy, token);
        await files.PasteAsync(original, "/batch/dest", true, Report, token);
        Assert.Single((await files.ListAsync("/batch", token)).Entries);
        Assert.Equal(2, (await files.ListAsync(copy.Path, token)).Entries.Count);
        await files.DeleteTreeAsync(Assert.Single((await files.ListAsync("/batch", token)).Entries), token);
        Assert.Empty((await files.ListAsync("/batch", token)).Entries);
    }
}

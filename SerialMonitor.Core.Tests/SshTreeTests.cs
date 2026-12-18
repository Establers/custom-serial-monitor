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
    public async Task MovingFiftyFilesDoesNotRescanDirectoriesForEachFile()
    {
        var token = Token;
        using var ssh = await SshSession.ConnectAsync(Target, Setting("PASSWORD"), Store, Accept, 80, 24, token);
        using var files = await ssh.OpenFilesAsync(token);
        var root = Directory.CreateDirectory(Path.Combine(Setting("ROOT"), "files", "bulk"));
        var from = root.CreateSubdirectory("from");
        var to = root.CreateSubdirectory("to");
        for (var i = 0; i < 50; i++)
            await File.WriteAllTextAsync(Path.Combine(from.FullName, $"{i}.txt"), i.ToString(), token);
        var entries = (await files.ListAsync("/bulk/from", token)).Entries;
        var log = Path.Combine(Setting("ROOT"), "bulk-listings");
        await File.WriteAllTextAsync(log, "", token); // Exclude the initial selection.

        await files.PasteAsync(entries, "/bulk/to", true, (_, _) => { }, token);

        Assert.Empty(from.GetFiles());
        Assert.Equal(50, to.GetFiles().Length);
        var reads = await File.ReadAllLinesAsync(log, token);
        var source = reads.Count(path => path == "/bulk/from");
        var destination = reads.Count(path => path == "/bulk/to");
        Assert.True(source == 0 && destination == 1, $"Directory listings: source {source}, destination {destination}");
    }

    [Fact(Skip = Skip, SkipUnless = nameof(Loopback))]
    public async Task BatchMoveProtectsExistingAndLateTargetsAndChecksSelectedMetadata()
    {
        var token = Token;
        using var ssh = await SshSession.ConnectAsync(Target, Setting("PASSWORD"), Store, Accept, 80, 24, token);
        using var files = await ssh.OpenFilesAsync(token);
        var root = Directory.CreateDirectory(Path.Combine(Setting("ROOT"), "files", "collision"));
        var from = root.CreateSubdirectory("from");
        var to = root.CreateSubdirectory("to");
        var first = Path.Combine(from.FullName, "a.txt");
        var second = Path.Combine(from.FullName, "b.txt");
        var conflict = Path.Combine(to.FullName, "b.txt");
        await File.WriteAllTextAsync(first, "first", token);
        await File.WriteAllTextAsync(second, "second", token);
        var entries = (await files.ListAsync("/collision/from", token)).Entries;
        Task Move() => files.PasteAsync(entries, "/collision/to", true, (_, _) => { }, token);

        await File.WriteAllTextAsync(conflict, "existing", token);
        await Assert.ThrowsAsync<IOException>(Move);
        Assert.True(File.Exists(first));
        Assert.Equal("existing", await File.ReadAllTextAsync(conflict, token));
        File.Delete(conflict);
        await File.WriteAllTextAsync(first, "replacement", token);
        await Assert.ThrowsAsync<IOException>(Move);
        Assert.True(File.Exists(first));

        entries = (await files.ListAsync("/collision/from", token)).Entries;
        await Assert.ThrowsAnyAsync<Renci.SshNet.Common.SshException>(Move);
        Assert.Equal("replacement", await File.ReadAllTextAsync(Path.Combine(to.FullName, "a.txt"), token));
        Assert.Equal("late", await File.ReadAllTextAsync(conflict, token));
        Assert.Equal("second", await File.ReadAllTextAsync(second, token));
    }

    [Fact(Skip = Skip, SkipUnless = nameof(Loopback))]
    public async Task RenameRefusesARotatedLogUntilReselected()
    {
        var token = Token;
        using var ssh = await SshSession.ConnectAsync(Target, Setting("PASSWORD"), Store, Accept, 80, 24, token);
        using var files = await ssh.OpenFilesAsync(token);
        var root = Directory.CreateDirectory(Path.Combine(Setting("ROOT"), "files", "rotate"));
        var path = Path.Combine(root.FullName, "device.log");
        var target = Path.Combine(root.FullName, "archive.log");
        await File.WriteAllTextAsync(path, "original", token);
        var selected = Assert.Single((await files.ListAsync("/rotate", token)).Entries);
        File.Move(path, path + ".1");
        await File.WriteAllTextAsync(path, "new log after rotation", token);

        await Assert.ThrowsAsync<IOException>(() => files.RenameAsync(selected, "archive.log", token));
        Assert.False(File.Exists(target));
        Assert.Equal("new log after rotation", await File.ReadAllTextAsync(path, token));
        var fresh = (await files.ListAsync("/rotate", token)).Entries.Single(e => e.Name == "device.log");
        await Assert.ThrowsAsync<IOException>(() => files.RenameAsync(fresh, "device.log.1", token));
        await files.RenameAsync(fresh, "archive.log", token);
        Assert.Equal("new log after rotation", await File.ReadAllTextAsync(target, token));
        Assert.Equal("original", await File.ReadAllTextAsync(path + ".1", token));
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

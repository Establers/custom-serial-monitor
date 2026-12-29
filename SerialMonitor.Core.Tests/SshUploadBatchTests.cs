using SerialMonitor.Ssh;

namespace SerialMonitor.Core.Tests;

public sealed partial class SshSessionTests
{
    [Fact(Skip = Skip, SkipUnless = nameof(Loopback))]
    public async Task FolderUploadUsesOneCounterAndCompletesOnlyAfterEveryRename()
    {
        var token = Token;
        using var ssh = await SshSession.ConnectAsync(Target, Setting("PASSWORD"), Store, Accept, 80, 24, token);
        using var files = await ssh.OpenFilesAsync(token);
        var source = _root.CreateSubdirectory("upload-logs");
        var nested = source.CreateSubdirectory("기록");
        nested.CreateSubdirectory("empty");
        for (var i = 0; i < 128; i++)
            await File.WriteAllTextAsync(Path.Combine((i % 2 == 0 ? source : nested).FullName, $"{i}.txt"),
                i == 0 ? "" : i.ToString(), token);
        var target = Path.Combine(Setting("ROOT"), "files", source.Name);
        var reports = new List<TransferProgress>();
        var result = await files.UploadTreeAsync(source.FullName, "/", SkipFile, (name, p) =>
        {
            Assert.Equal(source.Name, name);
            reports.Add(p);
            if (p.Percent == 100)
            {
                Assert.Equal(128, Directory.GetFiles(target, "*.txt", SearchOption.AllDirectories).Length);
                Assert.Empty(Directory.GetFiles(target, "*.part", SearchOption.AllDirectories));
            }
        }, token);

        Assert.Equal(new TransferResult(131, 0), result);
        Assert.True(Directory.Exists(Path.Combine(target, "기록", "empty")));
        var local = source.GetFiles("*", SearchOption.AllDirectories);
        foreach (var file in local)
        {
            var remote = Path.Combine(target, Path.GetRelativePath(source.FullName, file.FullName));
            Assert.Equal(await File.ReadAllBytesAsync(file.FullName, token), await File.ReadAllBytesAsync(remote, token));
        }
        Assert.All(reports, p => Assert.Equal(131, p.TotalItems));
        Assert.Equal(0, reports[0].Percent);
        Assert.Equal(131, reports[^1].ProcessedItems);
        Assert.Equal(local.Sum(f => f.Length), reports[^1].Bytes);
        Assert.All(reports.SkipLast(1), p => Assert.Equal(TransferStage.UploadingBatch, p.Stage));
        Assert.Single(reports, p => p.Percent == 100);
        Assert.Equal(TransferStage.Completed, reports[^1].Stage);
        Assert.Equal(reports.Select(p => p.Percent).Order(), reports.Select(p => p.Percent));
    }

    [Fact(Skip = Skip, SkipUnless = nameof(Loopback))]
    public async Task MultipleUploadRootsShareOneTotalAndOneOverwritePromptAtATime()
    {
        var token = Token;
        using var ssh = await SshSession.ConnectAsync(Target, Setting("PASSWORD"), Store, Accept, 80, 24, token);
        using var files = await ssh.OpenFilesAsync(token);
        var target = Directory.CreateDirectory(Path.Combine(Setting("ROOT"), "files", "upload-selection"));
        var folder = _root.CreateSubdirectory("logs");
        var remote = target.CreateSubdirectory("logs");
        for (var i = 0; i < 10; i++)
        {
            await File.WriteAllTextAsync(Path.Combine(folder.FullName, $"{i}.txt"), "new", token);
            await File.WriteAllTextAsync(Path.Combine(remote.FullName, $"{i}.txt"), "keep", token);
        }
        var extra = Path.Combine(_root.FullName, "extra.txt");
        await File.WriteAllTextAsync(extra, "extra", token);
        var active = 0;
        var calls = 0;
        async Task<bool> Confirm(string path)
        {
            Assert.Equal(1, Interlocked.Increment(ref active));
            calls++;
            await Task.Delay(10, token);
            Interlocked.Decrement(ref active);
            return path.EndsWith("/2.txt", StringComparison.Ordinal);
        }
        var reports = new List<TransferProgress>();
        var result = await files.UploadTreeAsync([folder.FullName, extra], "/upload-selection", Confirm,
            (_, p) => reports.Add(p), token);
        Assert.Equal(new TransferResult(3, 9), result);
        Assert.Equal(10, calls);
        Assert.All(reports, p => Assert.Equal(12, p.TotalItems));
        Assert.DoesNotContain(reports, p => p.Percent == 100);
        Assert.Equal("extra", await File.ReadAllTextAsync(Path.Combine(target.FullName, "extra.txt"), token));
        foreach (var file in remote.GetFiles())
            Assert.Equal(file.Name == "2.txt" ? "new" : "keep", await File.ReadAllTextAsync(file.FullName, token));
    }

    [Fact(Skip = Skip, SkipUnless = nameof(Loopback))]
    public async Task UploadRejectsDuplicateRootsAndRechecksQueuedSourcesBeforeWriting()
    {
        var token = Token;
        using var ssh = await SshSession.ConnectAsync(Target, Setting("PASSWORD"), Store, Accept, 80, 24, token);
        using var files = await ssh.OpenFilesAsync(token);
        var target = Directory.CreateDirectory(Path.Combine(Setting("ROOT"), "files", "upload-queue"));
        var first = _root.CreateSubdirectory("a/logs");
        var second = _root.CreateSubdirectory("b/logs");
        await Assert.ThrowsAsync<IOException>(() => files.UploadTreeAsync([first.FullName, second.FullName],
            "/upload-queue", Overwrite, (_, _) => { }, token));
        Assert.Empty(target.GetFileSystemInfos());

        var source = Path.Combine(first.FullName, "changed.txt");
        await File.WriteAllTextAsync(source, "original", token);
        var reports = new List<TransferProgress>();
        await Assert.ThrowsAsync<IOException>(() => files.UploadTreeAsync(first.FullName, "/upload-queue",
            Overwrite, (_, p) =>
            {
                reports.Add(p);
                if (reports.Count == 1) File.AppendAllText(source, " changed after scan");
            }, token));
        Assert.Empty(target.GetFiles("*", SearchOption.AllDirectories));
        Assert.DoesNotContain(reports, p => p.Percent == 100);
    }

    [Fact(Skip = Skip, SkipUnless = nameof(Loopback))]
    public async Task BatchUploadPreservesRemoteEditsMadeWhileConfirmingReplacement()
    {
        var token = Token;
        using var ssh = await SshSession.ConnectAsync(Target, Setting("PASSWORD"), Store, Accept, 80, 24, token);
        using var files = await ssh.OpenFilesAsync(token);
        var source = _root.CreateSubdirectory("upload-conflict");
        var target = Directory.CreateDirectory(Path.Combine(Setting("ROOT"), "files", source.Name));
        var path = Path.Combine(target.FullName, "config.txt");
        await File.WriteAllTextAsync(path, "keep", token);
        await File.WriteAllTextAsync(Path.Combine(source.FullName, "config.txt"), "new!", token);
        var modified = File.GetLastWriteTimeUtc(path);
        var reports = new List<TransferProgress>();
        await Assert.ThrowsAsync<IOException>(() => files.UploadTreeAsync(source.FullName, "/", name =>
        {
            Assert.Equal("/upload-conflict/config.txt", name);
            File.WriteAllText(path, "edit");
            File.SetLastWriteTimeUtc(path, modified);
            return Task.FromResult(true);
        }, (_, p) => reports.Add(p), token));
        Assert.Equal("edit", await File.ReadAllTextAsync(path, token));
        Assert.Empty(target.GetFiles("*.part"));
        Assert.DoesNotContain(reports, p => p.Percent == 100);
    }

    [Fact(Skip = Skip, SkipUnless = nameof(Loopback))]
    public async Task CancellingParallelUploadsRemovesRemotePartsAndKeepsPublishedFiles()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(40));
        var token = timeout.Token;
        using var ssh = await SshSession.ConnectAsync(Target, Setting("PASSWORD"), Store, Accept, 80, 24, token);
        using var files = await ssh.OpenFilesAsync(token);
        var source = _root.CreateSubdirectory("parallel-cancel");
        var data = new byte[1024 * 1024];
        for (var i = 0; i < 12; i++)
            await File.WriteAllBytesAsync(Path.Combine(source.FullName, $"{i}.bin"), data, token);
        var target = Directory.CreateDirectory(Path.Combine(Setting("ROOT"), "files", source.Name));
        var reports = new List<TransferProgress>();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        var opening = Path.Combine(Setting("ROOT"), "upload-opening");
        var work = files.UploadTreeAsync(source.FullName, "/", SkipFile, (_, p) => reports.Add(p), cancel.Token);
        try
        {
            while (!work.IsCompleted && !File.Exists(opening)) await Task.Delay(5, token);
            Assert.InRange(target.GetFiles("*.part").Length, 2, 8);
            cancel.Cancel();
        }
        finally { File.WriteAllText(opening + ".release", ""); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => work);
        Assert.Empty(target.GetFiles("*.part"));
        Assert.DoesNotContain(reports, p => p.Percent == 100);
        foreach (var saved in target.GetFiles("*.bin"))
            Assert.Equal(data, await File.ReadAllBytesAsync(saved.FullName, token));
    }
}

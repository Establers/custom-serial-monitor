using SerialMonitor.Ssh;

namespace SerialMonitor.Core.Tests;

public sealed partial class SshSessionTests
{
    [Fact]
    public void LargeDownloadInventoryRetainsOrderAndNestedTargetsBeyondMemoryLimit()
    {
        using var plan = new DownloadPlan();
        const int count = 10025;
        for (var i = 0; i < count; i++)
            plan.Add(new RemoteEntry($"{i}.txt", $"/logs/{i}.txt", false, true, i), $"local/기록/{i}");

        Assert.Equal(count, plan.Count);
        Assert.Equal((long)count * (count - 1) / 2, plan.Length);
        var index = 0;
        foreach (var (entry, directory) in plan.Files())
        {
            Assert.Equal(new RemoteEntry($"{index}.txt", $"/logs/{index}.txt", false, true, index), entry);
            Assert.Equal($"local/기록/{index++}", directory);
        }
        Assert.Equal(count, index);
    }

    [Fact(Skip = Skip, SkipUnless = nameof(Loopback))]
    public async Task FolderDownloadReportsOneMonotonicTransferIncludingNestedFiles()
    {
        var token = Token;
        using var ssh = await SshSession.ConnectAsync(Target, Setting("PASSWORD"), Store, Accept, 80, 24, token);
        using var files = await ssh.OpenFilesAsync(token);
        var root = Directory.CreateDirectory(Path.Combine(Setting("ROOT"), "files", "many-downloads"));
        var source = root.CreateSubdirectory("logs");
        var nested = source.CreateSubdirectory("nested");
        nested.CreateSubdirectory("empty");
        for (var i = 0; i < 128; i++)
        {
            var dir = i % 2 == 0 ? source : nested;
            await File.WriteAllTextAsync(Path.Combine(dir.FullName, $"{i}.txt"), i == 0 ? "" : i.ToString(), token);
        }
        var selected = Assert.Single((await files.ListAsync("/many-downloads", token)).Entries);
        var target = Path.Combine(_root.FullName, "장비 기록");
        var reports = new List<TransferProgress>();
        var result = await files.DownloadTreeAsync([selected with { Name = "장비 기록" }], _root.FullName,
            SkipFile, (name, p) =>
            {
                Assert.Equal("장비 기록", name);
                reports.Add(p);
                if (p.Percent == 100)
                    Assert.Equal(128, Directory.GetFiles(target, "*", SearchOption.AllDirectories).Length);
            }, token);
        Assert.Equal(new TransferResult(131, 0), result);
        Assert.True(Directory.Exists(Path.Combine(target, "nested", "empty")));
        Assert.False(Directory.Exists(Path.Combine(_root.FullName, "logs")));
        foreach (var file in source.GetFiles("*", SearchOption.AllDirectories))
        {
            var path = Path.Combine(target, Path.GetRelativePath(source.FullName, file.FullName));
            Assert.Equal(await File.ReadAllBytesAsync(file.FullName, token), await File.ReadAllBytesAsync(path, token));
        }
        Assert.InRange(reports.Count, 2, 127);
        Assert.Equal(100, reports[^1].Percent);
        Assert.Equal(131, reports[^1].ProcessedItems);
        Assert.All(reports, p => Assert.Equal(131, p.TotalItems));
        Assert.All(reports.SkipLast(1), p => Assert.Equal(TransferStage.DownloadingBatch, p.Stage));
        Assert.Single(reports, p => p.Stage == TransferStage.Completed);
        Assert.Equal(0, reports[0].Percent);
        Assert.True(reports.Select(p => p.Percent).SequenceEqual(reports.Select(p => p.Percent).Order()));
    }

    [Fact(Skip = Skip, SkipUnless = nameof(Loopback))]
    public async Task ParallelCancellationCleansAllPendingFilesBeforeReturning()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        using var ssh = await SshSession.ConnectAsync(Target, Setting("PASSWORD"), Store, Accept, 80, 24, token);
        using var files = await ssh.OpenFilesAsync(token);
        var source = Directory.CreateDirectory(Path.Combine(Setting("ROOT"), "files", "batch-cancel"));
        var content = new byte[1024 * 1024];
        for (var i = 0; i < 10; i++)
            await File.WriteAllBytesAsync(Path.Combine(source.FullName, $"{i}.bin"), content, token);
        var entries = (await files.ListAsync("/batch-cancel", token)).Entries;
        var reports = new List<TransferProgress>();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        var work = files.DownloadTreeAsync(entries, _root.FullName, SkipFile, (_, p) => reports.Add(p), cancel.Token);
        while (!work.IsCompleted && _root.GetFiles("*.part").Length < 2)
            await Task.Delay(5, token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => work);
        Assert.Empty(_root.GetFiles("*.part"));
        Assert.DoesNotContain(reports, p => p.Percent == 100);
        Assert.True(await files.DownloadAsync(entries[0], _root.FullName, Overwrite, Ignore, token));
        Assert.Equal(content, await File.ReadAllBytesAsync(Path.Combine(_root.FullName, entries[0].Name), token));
    }

    [Fact(Skip = Skip, SkipUnless = nameof(Loopback))]
    public async Task BatchVerificationFailurePreservesExistingFileAndStopsOtherWorkers()
    {
        var token = Token;
        using var ssh = await SshSession.ConnectAsync(Target, Setting("PASSWORD"), Store, Accept, 80, 24, token);
        using var files = await ssh.OpenFilesAsync(token);
        var source = Directory.CreateDirectory(Path.Combine(Setting("ROOT"), "files", "batch-failure"));
        const string name = "failed-verify.bin"; // The loopback server rejects its second CLOSE.
        await File.WriteAllTextAsync(Path.Combine(source.FullName, name), "remote", token);
        var target = Path.Combine(_root.FullName, name);
        await File.WriteAllTextAsync(target, "keep", token);
        await File.WriteAllBytesAsync(Path.Combine(source.FullName, "large.bin"), new byte[1024 * 1024], token);
        var entries = (await files.ListAsync("/batch-failure", token)).Entries;
        var reports = new List<TransferProgress>();
        await Assert.ThrowsAsync<Renci.SshNet.Common.SftpPermissionDeniedException>(() =>
            files.DownloadTreeAsync(entries, _root.FullName, Overwrite, (_, p) => reports.Add(p), token));
        Assert.Equal("keep", await File.ReadAllTextAsync(target, token));
        Assert.Empty(_root.GetFiles("*.part"));
        Assert.DoesNotContain(reports, p => p.Percent == 100);
    }

    [Fact(Skip = Skip, SkipUnless = nameof(Loopback))]
    public async Task BatchOverwritePromptsAreSerializedAndDeclinedFilesStayIntact()
    {
        var token = Token;
        using var ssh = await SshSession.ConnectAsync(Target, Setting("PASSWORD"), Store, Accept, 80, 24, token);
        using var files = await ssh.OpenFilesAsync(token);
        var source = Directory.CreateDirectory(Path.Combine(Setting("ROOT"), "files", "multi-overwrite"));
        for (var i = 0; i < 12; i++)
        {
            await File.WriteAllTextAsync(Path.Combine(source.FullName, $"{i}.txt"), "remote", token);
            await File.WriteAllTextAsync(Path.Combine(_root.FullName, $"{i}.txt"), "local", token);
        }
        var active = 0;
        async Task<bool> Decide(string path)
        {
            Assert.Equal(1, Interlocked.Increment(ref active));
            await Task.Delay(10, token);
            Interlocked.Decrement(ref active);
            return Path.GetFileName(path) == "5.txt";
        }
        var entries = (await files.ListAsync("/multi-overwrite", token)).Entries;
        var result = await files.DownloadTreeAsync(entries, _root.FullName, Decide, (_, _) => { }, token);
        Assert.Equal(new TransferResult(1, 11), result);
        foreach (var file in _root.GetFiles("*.txt"))
            Assert.Equal(file.Name == "5.txt" ? "remote" : "local", await File.ReadAllTextAsync(file.FullName, token));
        Assert.Empty(_root.GetFiles("*.part"));
    }
}

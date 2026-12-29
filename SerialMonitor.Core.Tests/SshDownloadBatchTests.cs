using SerialMonitor.Ssh;

namespace SerialMonitor.Core.Tests;

public sealed partial class SshSessionTests
{
    [Fact]
    public void LargeDownloadInventoryRetainsOrderAndNestedTargetsBeyondMemoryLimit()
    {
        using var plan = new TransferPlan();
        const int count = 10025;
        var modified = DateTime.UtcNow;
        TransferFile Item(int i) => new($"/logs/{i}.txt", $"{i}.txt", $"local/기록/{i}", i, i % 2 == 0, modified, 1);
        for (var i = 0; i < count; i++)
            plan.Add(Item(i));

        Assert.Equal(count, plan.Count);
        Assert.Equal((long)count * (count - 1) / 2, plan.Length);
        var index = 0;
        foreach (var file in plan.Files()) Assert.Equal(Item(index++), file);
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

    [Theory(Skip = Skip, SkipUnless = nameof(Loopback))]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueuedDownloadRejectsSourceChangesAfterCountingTheTree(bool keepSize)
    {
        var token = Token;
        using var ssh = await SshSession.ConnectAsync(Target, Setting("PASSWORD"), Store, Accept, 80, 24, token);
        using var files = await ssh.OpenFilesAsync(token);
        var remote = Directory.CreateDirectory(Path.Combine(Setting("ROOT"), "files", "download-queue"));
        var path = Path.Combine(remote.CreateSubdirectory("logs").FullName, "device.log");
        await File.WriteAllTextAsync(path, "first", token);
        var entries = (await files.ListAsync("/download-queue", token)).Entries;
        var local = Path.Combine(_root.CreateSubdirectory("logs").FullName, "device.log");
        await File.WriteAllTextAsync(local, "keep", token);
        var reports = new List<TransferProgress>();
        await Assert.ThrowsAsync<IOException>(() => files.DownloadTreeAsync(entries, _root.FullName, Overwrite,
            (_, p) =>
            {
                reports.Add(p);
                if (reports.Count != 1) return;
                if (keepSize) File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-5));
                else File.AppendAllText(path, " changed after scan");
            }, token));
        Assert.Equal("keep", await File.ReadAllTextAsync(local, token));
        Assert.NotEmpty(reports);
        Assert.DoesNotContain(reports, p => p.Percent == 100);
        Assert.Empty(_root.GetFiles("*.part", SearchOption.AllDirectories));
    }

    [Fact(Skip = Skip, SkipUnless = nameof(Loopback))]
    public async Task QueuedDownloadRechecksEveryFolderBelowTheDestination()
    {
        var token = Token;
        using var ssh = await SshSession.ConnectAsync(Target, Setting("PASSWORD"), Store, Accept, 80, 24, token);
        using var files = await ssh.OpenFilesAsync(token);
        var remote = Directory.CreateDirectory(Path.Combine(Setting("ROOT"), "files", "download-redirect"));
        var nested = remote.CreateSubdirectory("logs/nested");
        await File.WriteAllTextAsync(Path.Combine(nested.FullName, "device.log"), "remote", token);
        var entries = (await files.ListAsync("/download-redirect", token)).Entries;
        var output = _root.CreateSubdirectory("output");
        var other = _root.CreateSubdirectory("other");
        other.CreateSubdirectory("nested");
        var link = Path.Combine(_root.FullName, "link");
        if (OperatingSystem.IsWindows())
        {
            // Junctions work without Developer Mode or elevation on Windows.
            var start = new System.Diagnostics.ProcessStartInfo("pwsh") { UseShellExecute = false, CreateNoWindow = true };
            start.Environment["SM_LINK"] = link;
            start.Environment["SM_TARGET"] = other.FullName;
            start.ArgumentList.Add("-NoProfile");
            start.ArgumentList.Add("-Command");
            start.ArgumentList.Add("New-Item -ItemType Junction -Path $env:SM_LINK -Target $env:SM_TARGET -ErrorAction Stop | Out-Null");
            using var process = System.Diagnostics.Process.Start(start)!;
            await process.WaitForExitAsync(token);
            Assert.Equal(0, process.ExitCode);
        }
        else Directory.CreateSymbolicLink(link, other.FullName);

        var changed = false;
        await Assert.ThrowsAsync<IOException>(() => files.DownloadTreeAsync(entries, output.FullName, SkipFile,
            (_, _) =>
            {
                if (changed) return;
                var logs = Path.Combine(output.FullName, "logs");
                Directory.Move(logs, Path.Combine(output.FullName, "original"));
                Directory.Move(link, logs);
                changed = true;
            }, token));
        Assert.True(changed);
        Assert.Empty(other.GetFiles("*", SearchOption.AllDirectories));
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

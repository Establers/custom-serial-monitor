using SerialMonitor.Ssh;

namespace SerialMonitor.Core.Tests;

public sealed partial class SshSessionTests
{
    [Theory]
    [InlineData("..")]
    [InlineData("..\\boot.ini")]
    [InlineData("a/b")]
    [InlineData("CON.txt")]
    [InlineData("com1")]
    [InlineData("LPT².ini")]
    [InlineData("x:stream")]
    [InlineData("trailing.")]
    [InlineData("trailing ")]
    [InlineData("a\r\nb")]
    public void RemoteNamesCannotEscapeOrAliasWindowsTargets(string name) => Assert.False(SftpService.IsLocalName(name));

    [Fact]
    public void RemotePathsUseLinuxSeparatorsAndSingleComponents()
    {
        Assert.Equal("/logs", SftpService.Child("/", "logs"));
        Assert.Equal("/var/logs/한글.txt", SftpService.Child("/var/logs", "한글.txt"));
        Assert.True(SftpService.IsLocalName(".settings"));
        Assert.Throws<ArgumentException>(() => SftpService.Child("/boot", "../etc"));
        Assert.Throws<ArgumentException>(() => SftpService.Child("/boot", ".."));
    }

    [Fact]
    public void DragCopiesAreIsolatedAndNeverCleanUpNeighboringUserFiles()
    {
        var root = _root.FullName;
        Assert.Throws<ArgumentException>(() => new DragDownload(root, "../unsafe"));
        var first = new DragDownload(root, "config.json");
        File.WriteAllText(first.FilePath, "one");
        var second = new DragDownload(root, "config.json");
        File.WriteAllText(second.FilePath, "two");
        var unrelated = _root.CreateSubdirectory("drop-user");
        File.WriteAllText(Path.Combine(unrelated.FullName, "keep"), "keep");
        unrelated.LastWriteTimeUtc = DateTime.UtcNow.AddDays(-2);
        Directory.SetLastWriteTimeUtc(first.Folder, DateTime.UtcNow.AddDays(-2));
        var third = new DragDownload(root, "config.json");
        Assert.False(Directory.Exists(first.Folder));
        Assert.Equal("two", File.ReadAllText(second.FilePath));
        Assert.True(Directory.Exists(unrelated.FullName));
        second.Release();
        third.Release();
        Assert.False(File.Exists(second.FilePath));
    }

    [Fact]
    public async Task DragReleaseRetriesWhenTheLastReaderClosesLate()
    {
        if (!OperatingSystem.IsWindows()) return;
        var copy = new DragDownload(_root.FullName, "locked.txt");
        File.WriteAllText(copy.FilePath, "ready");
        Task<bool> cleanup;
        using (var reader = File.OpenRead(copy.FilePath))
        {
            cleanup = copy.ReleaseAsync();
            await Task.Delay(150, Token);
            Assert.False(cleanup.IsCompleted);
            Assert.True(File.Exists(copy.FilePath));
        }
        Assert.True(await cleanup.WaitAsync(TimeSpan.FromSeconds(6), Token));
        Assert.False(Directory.Exists(copy.Folder));
    }

    private static Task<bool> Overwrite(string _) => Task.FromResult(true);
    private static Task<bool> SkipFile(string _) => Task.FromResult(false);
    private static void Ignore(TransferProgress _) { }

    [Fact(Skip = Skip, SkipUnless = nameof(Loopback))]
    public async Task FailedAndCancelledListingsKeepTheLastSuccessfulDirectory()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        using var ssh = await SshSession.ConnectAsync(Target, Setting("PASSWORD"), Store, Accept, 80, 24, token);
        using var sftp = await ssh.OpenFilesAsync(token);
        var root = Setting("ROOT");
        foreach (var name in new[] { "nav-ok", "nav-denied", "nav-cancel" })
            Directory.CreateDirectory(Path.Combine(root, "files", name, "leaf"));

        var visible = await sftp.ListAsync("/nav-ok", token);
        await Assert.ThrowsAsync<Renci.SshNet.Common.SftpPermissionDeniedException>(
            () => sftp.ListAsync("/nav-denied", token));
        Assert.Equal("/nav-ok/leaf", (await sftp.ListAsync("leaf", token)).Path);
        Assert.Equal(visible.Path, (await sftp.ListAsync("..", token)).Path);

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        var listing = sftp.ListAsync("/nav-cancel", cancel.Token);
        try
        {
            while (!File.Exists(Path.Combine(root, "nav-started")) && !listing.IsCompleted)
                await Task.Delay(20, token);
            Assert.False(listing.IsCompleted);
            cancel.Cancel();
        }
        finally { File.WriteAllText(Path.Combine(root, "nav-resume"), ""); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => listing);
        Assert.Equal(visible.Path, (await sftp.ListAsync(null, token)).Path);
        Assert.Equal("/nav-ok/leaf", (await sftp.ListAsync("leaf", token)).Path);

        using var reconnected = await ssh.OpenFilesAsync(token);
        Assert.Equal("/nav-ok/leaf", (await reconnected.ListAsync("leaf", visible.Path, token)).Path);
        Assert.Equal("/nav-ok", (await reconnected.ListAsync("/nav-ok", visible.Path, token)).Path);
    }

    [Theory(Skip = Skip, SkipUnless = nameof(Loopback))]
    [InlineData("slow-copy.bin", TransferStage.Transferring)]
    [InlineData("slow-verify.bin", TransferStage.VerifyingRemote)]
    public async Task CancelDownloadDoesNotWaitForRemoteClose(string name, TransferStage stage)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        using var ssh = await SshSession.ConnectAsync(Target, Setting("PASSWORD"), Store, Accept, 80, 24, token);
        using var sftp = await ssh.OpenFilesAsync(token);
        var root = Setting("ROOT");
        await File.WriteAllTextAsync(Path.Combine(root, "files", name), "remote", token);
        var entry = (await sftp.ListAsync("/", token)).Entries.Single(e => e.Name == name);
        var dest = _root.CreateSubdirectory("out");
        var local = Path.Combine(dest.FullName, name);
        await File.WriteAllTextAsync(local, "keep", token);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        var progress = new List<TransferProgress>();
        var download = sftp.DownloadAsync(entry, dest.FullName, Overwrite, progress.Add, cancel.Token);
        bool stoppedBeforeReply;
        try
        {
            while (!File.Exists(Path.Combine(root, name + ".closing")) && !download.IsCompleted)
                await Task.Delay(20, token);
            Assert.False(download.IsCompleted);
            cancel.Cancel();
            stoppedBeforeReply = await Task.WhenAny(download, Task.Delay(2000, token)) == download;
        }
        finally { File.WriteAllText(Path.Combine(root, name + ".release"), ""); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download);
        Assert.True(stoppedBeforeReply, "Cancellation waited for the SFTP CLOSE reply.");
        Assert.Equal(stage, progress[^1].Stage);
        Assert.Equal(99, progress[^1].Percent);
        Assert.Equal("keep", await File.ReadAllTextAsync(local, token));
        Assert.Single(dest.GetFiles());
        Assert.True(await sftp.DownloadAsync(entry, dest.FullName, Overwrite, Ignore, token));
        Assert.Equal("remote", await File.ReadAllTextAsync(local, token));
    }

    [Fact(Skip = Skip, SkipUnless = nameof(Loopback))]
    public async Task FailedVerificationCloseDoesNotPublishTheDownload()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        using var ssh = await SshSession.ConnectAsync(Target, Setting("PASSWORD"), Store, Accept, 80, 24, token);
        using var sftp = await ssh.OpenFilesAsync(token);
        const string name = "failed-verify.bin";
        await File.WriteAllTextAsync(Path.Combine(Setting("ROOT"), "files", name), "remote", token);
        var entry = (await sftp.ListAsync("/", token)).Entries.Single(e => e.Name == name);
        var dest = _root.CreateSubdirectory("out");
        var progress = new List<TransferProgress>();
        await Assert.ThrowsAsync<Renci.SshNet.Common.SftpPermissionDeniedException>(() =>
            sftp.DownloadAsync(entry, dest.FullName, SkipFile, progress.Add, token));
        Assert.Equal(TransferStage.VerifyingRemote, progress[^1].Stage);
        Assert.Empty(dest.GetFiles());
    }

    [Fact(Skip = Skip, SkipUnless = nameof(Loopback))]
    public async Task DragCopyVerifiesTinyFileWithoutRescanningOrFollowingRedirectedPaths()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        using var ssh = await SshSession.ConnectAsync(Target, Setting("PASSWORD"), Store, Accept, 80, 24, token);
        using var sftp = await ssh.OpenFilesAsync(token);
        var directory = Directory.CreateDirectory(Path.Combine(Setting("ROOT"), "files", "single-list"));
        await File.WriteAllTextAsync(Path.Combine(directory.FullName, "tiny.txt"), "ready", token);
        await File.WriteAllTextAsync(Path.Combine(directory.FullName, "alias.txt"), "ready", token);
        var entries = (await sftp.ListAsync("/single-list", token)).Entries;
        var stages = new List<TransferStage>();
        var copy = await DragDownload.PrepareAsync(sftp, entries.Single(e => e.Name == "tiny.txt"),
            p => stages.Add(p.Stage), token);
        try
        {
            Assert.Equal("ready", await File.ReadAllTextAsync(copy.FilePath, token));
            Assert.Contains(TransferStage.VerifyingRemote, stages);
            Assert.Equal(TransferStage.Completed, stages[^1]);
        }
        finally { copy.Release(); }

        var alias = entries.Single(e => e.Name == "alias.txt");
        await Assert.ThrowsAsync<IOException>(() => sftp.DownloadAsync(alias, _root.FullName, SkipFile, Ignore, token));
        await Assert.ThrowsAsync<IOException>(() => sftp.PasteAsync(alias, "/logs", true, (_, _) => { }, token));
        Assert.True(File.Exists(Path.Combine(directory.FullName, alias.Name)));
        Assert.False(File.Exists(Path.Combine(_root.FullName, alias.Name)));
    }

    [Fact(Skip = Skip, SkipUnless = nameof(Loopback))]
    public async Task DragCopyVerifiesBeforeHandoffAndRejectsAStaleDisplayedSize()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        using var ssh = await SshSession.ConnectAsync(Target, Setting("PASSWORD"), Store, Accept, 80, 24, token);
        using var sftp = await ssh.OpenFilesAsync(token);
        var name = Guid.NewGuid().ToString("N") + ".log";
        var path = Path.Combine(Setting("ROOT"), "files", name);
        await File.WriteAllTextAsync(path, "ready", token);
        var entry = (await sftp.ListAsync("/", token)).Entries.Single(e => e.Name == name);
        var stages = new List<TransferStage>();
        var verified = await DragDownload.PrepareAsync(sftp, entry, p => stages.Add(p.Stage), token);
        try
        {
            Assert.Contains(TransferStage.VerifyingRemote, stages);
            Assert.Equal(TransferStage.Completed, stages[^1]);
            // A later drag may sweep old folders while Explorer is still
            // waiting for an overwrite decision on this one.
            if (OperatingSystem.IsWindows())
            {
                Directory.SetLastWriteTimeUtc(verified.Folder, DateTime.UtcNow.AddDays(-2));
                var next = new DragDownload(Path.GetDirectoryName(verified.Folder)!, name);
                next.Release();
            }
            Assert.Equal("ready", await File.ReadAllTextAsync(verified.FilePath, token));
        }
        finally { verified.Release(); }
        Assert.False(Directory.Exists(verified.Folder));
        await File.AppendAllTextAsync(path, " changed", token);
        await Assert.ThrowsAsync<IOException>(() => DragDownload.PrepareAsync(sftp, entry, Ignore, token));
    }

    [Theory(Skip = Skip, SkipUnless = nameof(Loopback))]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SingleFileTransferRejectsSourceReplacementDuringOverwritePrompt(bool upload)
    {
        var token = Token;
        using var ssh = await SshSession.ConnectAsync(Target, Setting("PASSWORD"), Store, Accept, 80, 24, token);
        using var files = await ssh.OpenFilesAsync(token);
        var folder = Directory.CreateDirectory(Path.Combine(Setting("ROOT"), "files", "single-" + upload));
        var local = Path.Combine(_root.FullName, "device.ini");
        var remote = Path.Combine(folder.FullName, "device.ini");
        var (source, destination) = upload ? (local, remote) : (remote, local);
        await File.WriteAllTextAsync(source, "first", token);
        await File.WriteAllTextAsync(destination, "keep", token);
        var listing = await files.ListAsync("/" + folder.Name, token);

        async Task<bool> Confirm(string _)
        {
            await File.WriteAllTextAsync(source, "other", token);
            File.SetLastWriteTimeUtc(source, DateTime.UtcNow.AddMinutes(-5));
            return true;
        }

        await Assert.ThrowsAsync<IOException>(() => upload
            ? files.UploadTreeAsync(local, listing.Path, Confirm, (_, _) => { }, token)
            : files.DownloadTreeAsync(listing.Entries, _root.FullName, Confirm, (_, _) => { }, token));
        Assert.Equal("other", await File.ReadAllTextAsync(source, token));
        Assert.Equal("keep", await File.ReadAllTextAsync(destination, token));
    }

    [Theory(Skip = Skip, SkipUnless = nameof(Loopback))]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LoopbackUploadPreservesSameSecondEdits(bool editDuringPrompt)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        using var ssh = await SshSession.ConnectAsync(Target, Setting("PASSWORD"), Store, Accept, 80, 24, token);
        using var sftp = await ssh.OpenFilesAsync(token);
        var name = Guid.NewGuid().ToString("N") + ".txt";
        var target = Path.Combine(Setting("ROOT"), "files", name);
        var source = Path.Combine(_root.FullName, name);
        var second = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 60).UtcDateTime;
        await File.WriteAllTextAsync(source, "new!", token);
        await File.WriteAllTextAsync(target, "old!", token);
        File.SetLastWriteTimeUtc(target, second.AddMilliseconds(100));
        void Edit()
        {
            File.WriteAllText(target, "edit");
            File.SetLastWriteTimeUtc(target, second.AddMilliseconds(700));
        }

        await Assert.ThrowsAsync<IOException>(() => sftp.UploadAsync(source, "/", path =>
        {
            Assert.Equal("/" + name, path);
            if (editDuringPrompt) Edit();
            return Task.FromResult(true);
        }, p => { if (!editDuringPrompt && p is { Stage: TransferStage.Transferring, Bytes: > 0 }) Edit(); }, token));
        Assert.Equal("edit", await File.ReadAllTextAsync(target, token));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(target)!, ".sm-*.part"));
    }

    public static bool PosixLoopback => Loopback && !OperatingSystem.IsWindows();

    [Fact(Skip = "Requires a POSIX loopback filesystem.", SkipUnless = nameof(PosixLoopback))]
    public async Task LoopbackUploadPreservesPermissionChanges()
    {
        if (OperatingSystem.IsWindows()) return;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        using var ssh = await SshSession.ConnectAsync(Target, Setting("PASSWORD"), Store, Accept, 80, 24, token);
        using var sftp = await ssh.OpenFilesAsync(token);
        var name = Guid.NewGuid().ToString("N") + ".txt";
        var target = Path.Combine(Setting("ROOT"), "files", name);
        var source = Path.Combine(_root.FullName, name);
        const UnixFileMode restricted = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        await File.WriteAllTextAsync(source, "new", token);
        await File.WriteAllTextAsync(target, "old", token);
        File.SetUnixFileMode(target, restricted | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        await Assert.ThrowsAsync<IOException>(() => sftp.UploadAsync(source, "/", Overwrite,
            p =>
            {
                if (!OperatingSystem.IsWindows() && p is { Stage: TransferStage.Transferring, Bytes: > 0 })
                    File.SetUnixFileMode(target, restricted);
            }, token));
        Assert.Equal(restricted, File.GetUnixFileMode(target));
        Assert.Equal("old", await File.ReadAllTextAsync(target, token));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(target)!, ".sm-*.part"));
    }

    [Theory(Skip = Skip, SkipUnless = nameof(Loopback))]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task LoopbackRejectsAnEditedDownloadSource(bool preserveTime, bool replace)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        using var ssh = await SshSession.ConnectAsync(Target, Setting("PASSWORD"), Store, Accept, 80, 24, token);
        using var sftp = await ssh.OpenFilesAsync(token);
        var name = Guid.NewGuid().ToString("N") + ".bin";
        var source = Path.Combine(Setting("ROOT"), "files", name);
        var originalTime = DateTime.UtcNow.AddHours(-1);
        var bytes = new byte[2 * 1024 * 1024];
        await File.WriteAllBytesAsync(source, bytes, token);
        File.SetLastWriteTimeUtc(source, originalTime);
        var entry = Assert.Single((await sftp.ListAsync(null, token)).Entries, e => e.Name == name);
        var directory = _root.CreateSubdirectory("download");
        var target = Path.Combine(directory.FullName, name);
        if (replace) await File.WriteAllTextAsync(target, "keep", token);

        var changed = false;
        var reports = new List<TransferProgress>();
        await Assert.ThrowsAsync<IOException>(() => sftp.DownloadAsync(entry, directory.FullName, Overwrite, p =>
        {
            reports.Add(p);
            if (changed || p.Stage != TransferStage.Transferring || p.Bytes == 0) return;
            Assert.InRange(p.Bytes, 1, bytes.Length - 1);
            Array.Fill(bytes, (byte)1);
            File.WriteAllBytes(source, bytes);
            if (preserveTime) File.SetLastWriteTimeUtc(source, originalTime);
            changed = true;
        }, token));
        Assert.True(changed);
        Assert.DoesNotContain(reports, p => p.Percent == 100 || p.Stage == TransferStage.Completed);
        if (replace) Assert.Equal("keep", await File.ReadAllTextAsync(target, token));
        else Assert.False(File.Exists(target));
        Assert.Empty(directory.GetFiles("*.part"));
    }

    [Theory(Skip = Skip, SkipUnless = nameof(Loopback))]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LoopbackDownloadPreservesLocalEditsWithIdenticalMetadata(bool editDuringPrompt)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        using var ssh = await SshSession.ConnectAsync(Target, Setting("PASSWORD"), Store, Accept, 80, 24, token);
        using var sftp = await ssh.OpenFilesAsync(token);
        var name = Guid.NewGuid().ToString("N") + ".bin";
        await File.WriteAllBytesAsync(Path.Combine(Setting("ROOT"), "files", name), new byte[1024 * 1024], token);
        var entry = Assert.Single((await sftp.ListAsync(null, token)).Entries, e => e.Name == name);
        var directory = _root.CreateSubdirectory("destination");
        var target = Path.Combine(directory.FullName, name);
        await File.WriteAllTextAsync(target, "keep", token);
        var modified = File.GetLastWriteTimeUtc(target);
        var edited = false;
        void Edit()
        {
            File.WriteAllText(target, "edit");
            File.SetLastWriteTimeUtc(target, modified);
            edited = true;
        }

        await Assert.ThrowsAsync<IOException>(() => sftp.DownloadAsync(entry, directory.FullName, path =>
        {
            Assert.Equal(target, path);
            if (editDuringPrompt) Edit();
            return Task.FromResult(true);
        }, p => { if (!edited && p is { Stage: TransferStage.Transferring, Bytes: > 0 }) Edit(); }, token));
        Assert.True(edited);
        Assert.Equal("edit", await File.ReadAllTextAsync(target, token));
        Assert.Equal(modified, File.GetLastWriteTimeUtc(target));
        Assert.Single(directory.GetFiles());
    }

    [Fact(Skip = Skip, SkipUnless = nameof(Loopback))]
    public async Task LoopbackSftpRoundTripCancellationAndConcurrentConsole()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(50));
        var token = timeout.Token;
        using var ssh = await SshSession.ConnectAsync(Target, Setting("PASSWORD"), Store, Accept, 80, 24, token);
        var response = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var console = ssh.RunAsync((output, _) =>
        {
            if (output.Span.IndexOf("echo"u8) >= 0) response.TrySetResult();
            return Task.CompletedTask;
        }, token);
        using var sftp = await ssh.OpenFilesAsync(token);
        var root = await sftp.ListAsync(null, token);
        var logs = Assert.Single(root.Entries, entry => entry.Directory && entry.Name == "logs");
        var folder = await sftp.ListAsync(logs.Path, token);
        var input = Path.Combine(_root.FullName, "진단.bin");
        var data = new byte[2 * 1024 * 1024 + 13];
        Random.Shared.NextBytes(data);
        await File.WriteAllBytesAsync(input, data, token);
        var progress = new List<TransferProgress>();
        Assert.True(await sftp.UploadAsync(input, folder.Path, SkipFile, p =>
        {
            if (progress.Count == 0) Assert.True(ssh.TrySend("echo"));
            progress.Add(p);
        }, token));
        await response.Task.WaitAsync(token);
        Assert.Equal(data.Length, progress.Last().Bytes);
        Assert.True(progress.Count >= 2);
        var remote = Assert.Single((await sftp.ListAsync(folder.Path, token)).Entries);
        Assert.Equal(data.Length, remote.Length);
        var destination = _root.CreateSubdirectory("out").FullName;
        var local = Path.Combine(destination, remote.Name);
        await File.WriteAllTextAsync(local, "keep", token);
        Assert.False(await sftp.DownloadAsync(remote, destination, SkipFile, Ignore, token));
        using (var cancel = CancellationTokenSource.CreateLinkedTokenSource(token))
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                sftp.DownloadAsync(remote, destination, Overwrite, p =>
                {
                    if (p is { Stage: TransferStage.Transferring, Bytes: > 0 }) cancel.Cancel();
                }, cancel.Token));
        Assert.Equal("keep", await File.ReadAllTextAsync(local, token));
        Assert.Single(Directory.GetFiles(destination));

        await Assert.ThrowsAsync<IOException>(() => sftp.DownloadAsync(remote, destination, Overwrite, p =>
        {
            if (p is { Stage: TransferStage.Transferring, Bytes: > 0 }) File.WriteAllText(local, "edited while downloading");
        }, token));
        Assert.Equal("edited while downloading", await File.ReadAllTextAsync(local, token));
        Assert.Single(Directory.GetFiles(destination));

        await File.WriteAllBytesAsync(input, new byte[1024 * 1024], token);
        Assert.False(await sftp.UploadAsync(input, folder.Path, SkipFile, Ignore, token));
        using (var cancel = CancellationTokenSource.CreateLinkedTokenSource(token))
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                sftp.UploadAsync(input, folder.Path, Overwrite, p =>
                {
                    if (p is { Stage: TransferStage.Transferring, Bytes: > 0 }) cancel.Cancel();
                }, cancel.Token));
        Assert.Equal(remote, Assert.Single((await sftp.ListAsync(folder.Path, token)).Entries));
        Assert.True(await sftp.DownloadAsync(remote, destination, Overwrite, Ignore, token));
        Assert.Equal(data, await File.ReadAllBytesAsync(local, token));
        Assert.True(await sftp.UploadAsync(input, folder.Path, Overwrite, Ignore, token));
        var uploaded = Assert.Single((await sftp.ListAsync(folder.Path, token)).Entries);
        await sftp.RenameAsync(uploaded, "after.bin", token);
        var renamed = Assert.Single((await sftp.ListAsync(folder.Path, token)).Entries);
        Assert.Equal("after.bin", renamed.Name);
        Assert.Equal(1024 * 1024, renamed.Length);
        await sftp.DeleteAsync(renamed, token);
        Assert.Empty((await sftp.ListAsync(folder.Path, token)).Entries);
        Assert.True(ssh.TrySend("exit\r"));
        await console;
    }
}

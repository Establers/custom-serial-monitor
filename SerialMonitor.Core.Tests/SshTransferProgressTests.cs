using System.Security.Cryptography;
using SerialMonitor.Ssh;

namespace SerialMonitor.Core.Tests;

public sealed partial class SshSessionTests
{
    [Fact]
    public void OnlyPublicationCanShowOneHundredPercent()
    {
        foreach (var stage in Enum.GetValues<TransferStage>())
        {
            foreach (var length in new[] { 0L, 1L, 65536L, long.MaxValue })
            {
                var progress = new TransferProgress(length, length, 0, stage);
                Assert.Equal(stage == TransferStage.Completed, progress.Percent == 100);
            }
        }
        Assert.Equal(99, new TransferProgress(9999, 10000, 10).Percent);
        Assert.Null(new TransferProgress(0, 0, 0, TransferStage.Saving).Percent);
    }

    [Fact]
    public async Task LocalVerificationCanBeCancelledMidReadWithoutReplacingTheFile()
    {
        var path = Path.Combine(_root.FullName, "settings.bin");
        var pending = path + ".part";
        var data = new byte[1024 * 1024];
        await File.WriteAllBytesAsync(path, data, Token);
        await File.WriteAllTextAsync(pending, "new", Token);
        var reports = new List<TransferProgress>();
        var destination = await DownloadDestination.ConfirmAsync(path, Overwrite, Token, reports.Add);
        Assert.NotNull(destination);
        Assert.All(reports, p => Assert.Equal(TransferStage.CheckingDestination, p.Stage));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => destination.PublishAsync(pending, cancel.Token, p =>
        {
            reports.Add(p);
            if (p is { Stage: TransferStage.VerifyingLocal, Bytes: > 0 })
            {
                Assert.InRange(p.Bytes, 1, data.Length - 1);
                cancel.Cancel();
            }
        }));
        Assert.True(cancel.IsCancellationRequested);
        Assert.DoesNotContain(reports, p => p.Percent == 100 || p.Stage == TransferStage.Saving);
        Assert.Equal(data, await File.ReadAllBytesAsync(path, Token));
    }

    [Fact]
    public async Task VerificationReusesOneBoundedBufferForALargeSource()
    {
        using var source = new LargeSource();
        var digest = await TransferStream.DigestAsync(source, LargeSource.Size, TransferStage.VerifyingRemote, Ignore, Token);
        Assert.Equal(SHA256.HashSizeInBytes, digest.Length);
        Assert.Equal(LargeSource.Size, source.Total);
    }

    private sealed class LargeSource : MemoryStream
    {
        internal const int Size = 64 * 1024 * 1024;
        internal int Total { get; private set; }
        private Memory<byte>? _first;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _first ??= buffer;
            Assert.True(buffer.Equals(_first.Value));
            Assert.InRange(buffer.Length, 1, 65536);
            var read = Math.Min(buffer.Length, Size - Total);
            Total += read;
            return ValueTask.FromResult(read);
        }
    }

    [Theory(Skip = Skip, SkipUnless = nameof(Loopback))]
    [InlineData(0)]
    [InlineData(1048576)]
    public async Task LoopbackProgressCompletesOnlyAfterRenameAndMove(int size)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        using var ssh = await SshSession.ConnectAsync(Target, Setting("PASSWORD"), Store, Accept, 80, 24, token);
        using var sftp = await ssh.OpenFilesAsync(token);
        var name = Guid.NewGuid().ToString("N") + ".bin";
        var local = Path.Combine(_root.FullName, name);
        var remote = Path.Combine(Setting("ROOT"), "files", name);
        var data = new byte[size];
        await File.WriteAllBytesAsync(local, data, token);
        await File.WriteAllTextAsync(remote, "previous remote", token);
        var reports = new List<TransferProgress>();
        void Report(TransferProgress p, string target)
        {
            reports.Add(p);
            if (p.Percent == 100)
            {
                Assert.Equal(TransferStage.Completed, p.Stage);
                Assert.Equal(data, File.ReadAllBytes(target));
            }
        }
        void CheckStages(params TransferStage[] expected)
        {
            var stages = reports.Where((p, i) => i == 0 || reports[i - 1].Stage != p.Stage).Select(p => p.Stage);
            Assert.Equal(expected, stages);
            Assert.Equal(100, reports[^1].Percent);
            Assert.Equal(size, reports[^1].Bytes);
            Assert.Single(reports, p => p.Percent == 100);
            foreach (var group in reports.GroupBy(p => p.Stage).Where(g => g.Key != TransferStage.Completed))
                Assert.Equal(0, group.First().Bytes);
        }

        Assert.True(await sftp.UploadAsync(local, "/", Overwrite, p => Report(p, remote), token));
        CheckStages(TransferStage.CheckingDestination, TransferStage.Transferring, TransferStage.VerifyingRemote,
            TransferStage.Saving, TransferStage.Completed);
        var entry = Assert.Single((await sftp.ListAsync(null, token)).Entries, e => e.Name == name);
        await File.WriteAllTextAsync(local, "previous local", token);
        reports.Clear();
        Assert.True(await sftp.DownloadAsync(entry, _root.FullName, Overwrite, p => Report(p, local), token));
        CheckStages(TransferStage.CheckingDestination, TransferStage.Transferring, TransferStage.VerifyingRemote,
            TransferStage.VerifyingLocal, TransferStage.Saving, TransferStage.Completed);
        if (size > 0)
            Assert.Contains(reports, p => p.Stage == TransferStage.VerifyingRemote && p.Bytes > 0 &&
                p.Bytes < size && p.BytesPerSecond > 0 && p.Percent is > 0 and < 100);
    }

    [Theory(Skip = Skip, SkipUnless = nameof(Loopback))]
    [InlineData(TransferStage.VerifyingRemote)]
    [InlineData(TransferStage.VerifyingLocal)]
    [InlineData(TransferStage.Saving)]
    public async Task LoopbackCancellationAfterDownloadPreservesTargetAndCleansUp(TransferStage stage)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        using var ssh = await SshSession.ConnectAsync(Target, Setting("PASSWORD"), Store, Accept, 80, 24, token);
        using var sftp = await ssh.OpenFilesAsync(token);
        var name = Guid.NewGuid().ToString("N") + ".bin";
        var dir = _root.CreateSubdirectory("cancel");
        var local = Path.Combine(dir.FullName, name);
        var data = new byte[1024 * 1024];
        await File.WriteAllBytesAsync(Path.Combine(Setting("ROOT"), "files", name), data, token);
        var entry = Assert.Single((await sftp.ListAsync(null, token)).Entries, e => e.Name == name);
        data[0] = 42;
        await File.WriteAllBytesAsync(local, data, token);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        var reports = new List<TransferProgress>();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sftp.DownloadAsync(entry, dir.FullName, Overwrite, p =>
        {
            reports.Add(p);
            if (p.Stage == stage && (p.Bytes > 0 || stage == TransferStage.Saving)) cancel.Cancel();
        }, cancel.Token));
        token.ThrowIfCancellationRequested();
        Assert.Equal(stage, reports[^1].Stage);
        Assert.DoesNotContain(reports, p => p.Percent == 100 || p.Stage == TransferStage.Completed);
        Assert.Equal(data, await File.ReadAllBytesAsync(local, token));
        Assert.Single(dir.GetFiles());
    }
}

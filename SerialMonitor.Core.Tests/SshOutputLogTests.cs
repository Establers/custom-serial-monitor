using System.Text;
using SerialMonitor.Ssh;

namespace SerialMonitor.Core.Tests;

public sealed class SshOutputLogTests
{
    private static readonly SshProfile Device = new("board", "::1", 2222, "test", null);

    [Fact]
    public async Task KeepsOutputBytesInOrderAcrossBufferReuseAndDrainsOnClose()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var folder = Path.Combine(directory.FullName, "logs");
            var bytes = Encoding.UTF8.GetBytes("\u001b[31m한글\u001b[0m\r\nlast line");
            var log = await SshOutputLog.StartAsync(folder, Device, token);
            await using (log)
            {
                var buffer = new byte[1];
                foreach (var value in bytes)
                {
                    buffer[0] = value;
                    Assert.True(log.TryWrite(buffer));
                    buffer[0] = 0;
                }
            }
            Assert.False(log.TryWrite(bytes));
            Assert.Equal(bytes, await File.ReadAllBytesAsync(log.FilePath, token));
            await using var second = await SshOutputLog.StartAsync(folder, Device, token);
            Assert.NotEqual(log.FilePath, second.FilePath);
            Assert.Equal(2, Directory.GetFiles(folder, "*.log").Length);
            Assert.Equal(bytes, await File.ReadAllBytesAsync(log.FilePath, token));
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task CancelledStartCreatesNoFile()
    {
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancelled.Cancel();
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                SshOutputLog.StartAsync(directory.FullName, Device, cancelled.Token));
            Assert.Empty(directory.GetFiles());
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task FailedWriteIsReportedAndRejectsLaterOutput()
    {
        var log = new SshOutputLog("error.log", new MemoryStream([], writable: false));
        Assert.True(log.TryWrite(new byte[] { 1 }));
        await Assert.ThrowsAsync<NotSupportedException>(() => log.Completion.WaitAsync(TestContext.Current.CancellationToken));
        Assert.False(log.TryWrite(new byte[] { 2 }));
    }

    [Fact]
    public async Task SlowStorageStopsAtABoundAndKeepsAcceptedData()
    {
        var output = new PausedStream();
        var log = new SshOutputLog("slow.log", output);
        var chunk = new byte[32768];
        var accepted = 0;
        try
        {
            while (accepted < 512 && log.TryWrite(chunk)) accepted++;
            Assert.InRange(accepted, 1, 511);
        }
        finally { output.Resume.TrySetResult(); }
        await Assert.ThrowsAsync<IOException>(() => log.Completion.WaitAsync(TestContext.Current.CancellationToken));
        Assert.Equal(accepted * chunk.Length, output.ToArray().Length);
    }

    private sealed class PausedStream : MemoryStream
    {
        internal TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Resume.Task.WaitAsync(cancellationToken);
            await base.WriteAsync(buffer, cancellationToken);
        }
    }
}

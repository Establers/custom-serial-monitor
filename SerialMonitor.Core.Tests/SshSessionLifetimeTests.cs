using System.Net;
using System.Net.Sockets;
using SerialMonitor.Ssh;

namespace SerialMonitor.Core.Tests;

public sealed partial class SshSessionTests
{
    [Fact]
    public async Task CancelAfterServerGreetingDoesNotWaitForKeyExchangeTimeout()
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Token);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var profile = new SshProfile("local", "127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port, "test", null);
        var pending = Task.Run(() => SshSession.ConnectAsync(profile, "sample", Store, Deny, 80, 24, cancel.Token), Token);
        using var peer = await listener.AcceptTcpClientAsync(limit.Token);
        using var wire = peer.GetStream();
        var buffer = new byte[4096];
        while (true)
        {
            var n = await wire.ReadAsync(buffer, limit.Token);
            Assert.True(n > 0);
            if (buffer.AsSpan(0, n).Contains((byte)'\n')) break;
        }
        await wire.WriteAsync("SSH-2.0-local_fixture\r\n"u8.ToArray(), limit.Token);
        Assert.True(await wire.ReadAsync(buffer, limit.Token) > 0);
        await cancel.CancelAsync();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            pending.WaitAsync(TimeSpan.FromSeconds(3), limit.Token));
        Assert.Equal(cancel.Token, error.CancellationToken);
    }

    [Fact(Skip = Skip, SkipUnless = nameof(Loopback))]
    public async Task TransportLossStopsInputEvenWhenTheLastFrameIsPending()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        stop.CancelAfter(TimeSpan.FromSeconds(15));
        var token = stop.Token;
        using var session = await SshSession.ConnectAsync(Target, Setting("PASSWORD"), Store, Accept, 80, 24, token);
        var rendering = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ack = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = session.RunAsync((_, ct) =>
        {
            rendering.TrySetResult();
            return ack.Task.WaitAsync(ct);
        }, token);
        try
        {
            await rendering.Task.WaitAsync(token);
            Assert.True(session.TrySend("abort"));
            while (session.TransportConnected) await Task.Delay(10, token);
            Assert.False(session.TrySend("late"));
            Assert.False(session.TryPaste("late"));
            Assert.False(session.Resize(111, 42));
        }
        finally
        {
            ack.TrySetResult();
            var failure = await Record.ExceptionAsync(() => run.WaitAsync(TimeSpan.FromSeconds(3), token));
            Assert.True(failure is null or Renci.SshNet.Common.SshException or IOException or SocketException,
                failure?.ToString());
        }
    }

    [Fact(Skip = Skip, SkipUnless = nameof(Loopback))]
    public async Task CancellingWhenThePeerStopsReadingReleasesBlockedWriter()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        stop.CancelAfter(TimeSpan.FromSeconds(25));
        var token = stop.Token;
        using var session = await SshSession.ConnectAsync(Target, Setting("PASSWORD"), Store, Accept, 80, 24, token);
        var run = Task.Run(() => session.RunAsync((_, _) => Task.CompletedTask, token), token);
        Assert.True(session.TrySend("pause-reader"));
        while (!File.Exists(Path.Combine(Setting("ROOT"), "reader-paused"))) await Task.Delay(10, token);
        var data = new string('a', 65536);
        for (var i = 0; i < 96; i++) Assert.True(session.TrySend(data));
        await Task.Delay(750, token);
        await stop.CancelAsync();
        var failure = await Record.ExceptionAsync(() => run.WaitAsync(TimeSpan.FromSeconds(4), Token));
        Assert.True(failure is null or OperationCanceledException, failure?.ToString());
        Assert.False(session.TrySend("late"));
    }
}

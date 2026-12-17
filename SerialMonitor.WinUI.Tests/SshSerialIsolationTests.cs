using System.Text;
using SerialMonitor.Ssh;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;

namespace SerialMonitor.WinUI.Tests;

public sealed class SshSerialIsolationTests
{
    public static bool Loopback => Environment.GetEnvironmentVariable("SM_TEST_SSH_PORT") is not null;

    [Fact(Skip = "Run scripts/test_ssh_loopback.py --project SerialMonitor.WinUI.Tests", SkipUnless = nameof(Loopback))]
    public async Task MockRxDrainsToDiskDuringFileTransferAndRemoteShellExit()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var rounds = int.Parse(Environment.GetEnvironmentVariable("SM_TEST_SSH_SERIAL_ROUNDS") ?? "1");
        Assert.InRange(rounds, 1, 100);
        timeout.CancelAfter(TimeSpan.FromSeconds(90 + (rounds - 1) * 15));
        var token = timeout.Token;
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var settings = new SerialSettings { PortName = "MOCK" };
            await using var serial = new SerialService();
            await using var writer = new FileLogWriter();
            var pipeline = new LogPipeline(new EncodingDecoder(), new LineParser());
            await writer.StartAsync(root.FullName, token);
            await serial.ConnectAsync(settings, new SerialReceiveOptions(), token);
            await pipeline.StartAsync(serial.ReceivedBytes, settings, token);
            var consumer = Task.Run(async () =>
            {
                await foreach (var line in pipeline.Logs.ReadAllAsync(token))
                    Assert.True(writer.TryEnqueue(line));
            }, token);

            try
            {
                var profile = new SshProfile("loopback", "127.0.0.1",
                    int.Parse(Environment.GetEnvironmentVariable("SM_TEST_SSH_PORT")!), "test", null);
                var path = Path.Combine(root.FullName, "mixed.bin");
                await File.WriteAllBytesAsync(path, new byte[8 * 1024 * 1024], token);
                const int count = 10000;
                for (var round = 0; round < rounds; round++)
                {
                    using var ssh = await SshSession.ConnectAsync(profile,
                        Environment.GetEnvironmentVariable("SM_TEST_SSH_PASSWORD")!, new(root.FullName),
                        (prompt, _) => Task.FromResult(round == 0 &&
                            prompt.Fingerprint == "ssh-ed25519 " + Environment.GetEnvironmentVariable("SM_TEST_SSH_PIN")),
                        100, 30, token);
                    var shell = ssh.RunAsync((_, _) => Task.CompletedTask, token);
                    using var files = await ssh.OpenFilesAsync(token);
                    var folder = await files.ListAsync(null, token);
                    async Task SendDuringAsync(TransferStage stage, int first, Func<Action<TransferProgress>, Task<bool>> start)
                    {
                        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        var transfer = start(p =>
                        {
                            if (p.Stage == stage && p.Bytes > 0 && p.Bytes < p.Length) started.TrySetResult();
                        });
                        await Task.WhenAny(started.Task, transfer).WaitAsync(token);
                        if (transfer.IsCompleted) Assert.True(await transfer);
                        Assert.True(started.Task.IsCompletedSuccessfully);
                        for (var i = first; i < first + count / 2; i++)
                        {
                            var packet = $"uart-{round * count + i:D5}";
                            await serial.SendBytesAsync(Encoding.UTF8.GetBytes(packet), packet, token);
                            if (i == count / 2)
                            {
                                Assert.True(ssh.TrySend("exit\r"));
                                await shell.WaitAsync(token);
                            }
                            if (i % 100 == 0) await Task.Delay(2, token);
                        }
                        Assert.True(await transfer);
                    }

                    await SendDuringAsync(TransferStage.Transferring, 0, report =>
                        files.UploadAsync(path, folder.Path, _ => Task.FromResult(round > 0), report, token));
                    var entry = Assert.Single((await files.ListAsync(null, token)).Entries, e => e.Name == "mixed.bin");
                    await SendDuringAsync(TransferStage.VerifyingRemote, count / 2, report =>
                        files.DownloadAsync(entry, root.FullName, _ => Task.FromResult(true), report, token));
                }
                Assert.True(serial.IsConnected);
                await serial.DisconnectAsync(token);
                await pipeline.DrainAsync(token);
                await consumer.WaitAsync(token);
                await writer.StopAsync(token);
                Assert.Equal(0, writer.DroppedLineCount);
                Assert.Equal(0, writer.AbandonedLineCount);
                Assert.Equal(writer.AcceptedLineCount, writer.DurableLineCount);
                Assert.Equal(0, serial.ConnectionErrorCount);
                Assert.Equal(0, pipeline.DecodeErrorCount);
                var markers = 0;
                await foreach (var line in File.ReadLinesAsync(writer.LastLogFilePath!, token))
                {
                    Assert.DoesNotContain("xterm-256color", line);
                    Assert.DoesNotContain("exit", line);
                    if (line.Contains("uart-", StringComparison.Ordinal))
                        Assert.EndsWith($"uart-{markers++:D5}", line);
                }
                Assert.Equal(rounds * count, markers);
            }
            finally { await pipeline.StopAsync(CancellationToken.None); }
        }
        finally { root.Delete(true); }
    }
}

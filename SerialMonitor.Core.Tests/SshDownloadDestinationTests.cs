using SerialMonitor.Ssh;

namespace SerialMonitor.Core.Tests;

// Exercise the real destination filesystem on Windows CI without an SSH server.
public sealed partial class SshSessionTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DownloadChecksLocalContentBeforePromptAndAtPublication(bool editDuringPrompt)
    {
        var path = Path.Combine(_root.FullName, "firmware.bin");
        var pending = path + ".part";
        await File.WriteAllTextAsync(path, "old!", Token);
        await File.WriteAllTextAsync(pending, "download", Token);
        var modified = File.GetLastWriteTimeUtc(path);
        void Edit()
        {
            File.WriteAllText(path, "edit");
            File.SetLastWriteTimeUtc(path, modified);
        }

        var destination = await DownloadDestination.ConfirmAsync(path, _ =>
        {
            if (editDuringPrompt) Edit();
            return Task.FromResult(true);
        }, Token, Ignore);
        Assert.NotNull(destination);
        if (!editDuringPrompt) Edit();
        await Assert.ThrowsAsync<IOException>(() => destination.PublishAsync(pending, Token, Ignore));
        Assert.Equal("edit", await File.ReadAllTextAsync(path, Token));
    }

    [Fact]
    public async Task DownloadRequiresReadableTargetBothBeforeAndAfterConfirmation()
    {
        var path = Path.Combine(_root.FullName, "config.txt");
        var pending = path + ".part";
        await File.WriteAllTextAsync(path, "original", Token);
        await File.WriteAllTextAsync(pending, "replacement", Token);
        using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            await Assert.ThrowsAnyAsync<IOException>(() => DownloadDestination.ConfirmAsync(path,
                _ => throw new InvalidOperationException("Must not prompt before verifying"), Token, Ignore));

        var destination = await DownloadDestination.ConfirmAsync(path, Overwrite, Token, Ignore);
        Assert.NotNull(destination);
        using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            await Assert.ThrowsAnyAsync<IOException>(() => destination.PublishAsync(pending, Token, Ignore));
        Assert.Equal("original", await File.ReadAllTextAsync(path, Token));
        await destination.PublishAsync(pending, Token, Ignore);
        Assert.Equal("replacement", await File.ReadAllTextAsync(path, Token));
    }

    [Fact]
    public async Task DownloadNeverOverwritesANewlyCreatedDestination()
    {
        var path = Path.Combine(_root.FullName, "new.bin");
        var destination = await DownloadDestination.ConfirmAsync(path, SkipFile, Token, Ignore);
        Assert.NotNull(destination);
        await File.WriteAllTextAsync(path, "created after download started", Token);
        await File.WriteAllTextAsync(path + ".part", "download", Token);
        await Assert.ThrowsAnyAsync<IOException>(() => destination.PublishAsync(path + ".part", Token, Ignore));
        Assert.Equal("created after download started", await File.ReadAllTextAsync(path, Token));
    }
}

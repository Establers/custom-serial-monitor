using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;

namespace SerialMonitor.WinUI.Tests;

public sealed class ProfileResetSessionTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "ProfileResetTests", Guid.NewGuid().ToString("N"));
    private string ProfilePath => Path.Combine(_directory, "default.json");

    [Fact]
    public async Task UnconfirmedResetKeepsDiskAndBacksUpEvenUnsavedSteps()
    {
        var token = TestContext.Current.CancellationToken;
        var service = new ProfileService();
        var profile = await service.LoadAsync(ProfilePath, token);
        var original = await File.ReadAllBytesAsync(ProfilePath, token);
        profile.CommandSequences.Add(new CommandSequence
        {
            Name = "unsaved", Steps = [new CommandSequenceStep { CommandText = "status" }]
        });
        var session = new ProfileResetSession();
        await session.BeginAsync(ProfilePath, profile, token);
        var backup = session.BackupPath;
        Assert.NotNull(backup);
        var defaults = service.CreateDefaultProfile();
        Task Save() => service.SaveAsync(ProfilePath, defaults, token);
        Assert.False(await session.SaveAsync(Save));
        Assert.Equal(original, await File.ReadAllBytesAsync(ProfilePath, token));
        await Assert.ThrowsAsync<IOException>(() => session.SaveAsync(() => throw new IOException(), explicitSave: true));
        Assert.False(await session.SaveAsync(Save));
        Assert.True(await session.SaveAsync(Save, explicitSave: true));
        Assert.False(session.Pending);
        Assert.True(await session.SaveAsync(Save));
        var restored = await new ProfileService().LoadAsync(backup, token);
        Assert.Equal("status", Assert.Single(Assert.Single(restored.CommandSequences).Steps).CommandText);
    }

    [Fact]
    public async Task FailedBackupDoesNotEnterPreviewAndLoadRestoresAutomaticSaving()
    {
        var token = TestContext.Current.CancellationToken;
        var session = new ProfileResetSession();
        var snapshot = new ProfileService().CreateDefaultProfile();
        Directory.CreateDirectory(_directory);
        await File.WriteAllTextAsync(ProfilePath, "unchanged", token);
        await Assert.ThrowsAnyAsync<IOException>(() => session.BeginAsync(Path.Combine(ProfilePath, "bad"), snapshot, token));
        Assert.False(session.Pending);
        await session.BeginAsync(ProfilePath, snapshot, token);
        Assert.True(session.Pending);
        session.Loaded();
        Assert.True(await session.SaveAsync(() => Task.CompletedTask));
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }
}

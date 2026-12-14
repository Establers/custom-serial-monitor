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
        var service = new ProfileService();
        var snapshot = service.CreateDefaultProfile();
        Directory.CreateDirectory(_directory);
        snapshot.CurrentSessionName = "saved";
        await service.SaveAsync(ProfilePath, snapshot, token);
        await Assert.ThrowsAnyAsync<IOException>(() => session.BeginAsync(Path.Combine(ProfilePath, "bad"), snapshot, token));
        Assert.False(session.Pending);
        snapshot.CurrentSessionName = "unsaved";
        await session.BeginAsync(ProfilePath, snapshot, token);
        Assert.True(session.Pending);
        AppProfile? restored = null;
        await session.LoadAsync(service, ProfilePath, profile => restored = profile, token);
        Assert.Equal("saved", restored?.CurrentSessionName);
        Assert.False(session.Pending);
        Assert.Null(session.BackupPath);
        Assert.True(await session.SaveAsync(() => Task.CompletedTask));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{broken")]
    [InlineData("")]
    [InlineData(null)]
    public async Task FailedRestoreKeepsPreviewBackupAndShutdownGuardUntilSavedFileReturns(string? contents)
    {
        var token = TestContext.Current.CancellationToken;
        var service = new ProfileService();
        var saved = await service.LoadAsync(ProfilePath, token);
        var original = await File.ReadAllBytesAsync(ProfilePath, token);
        var previousLoads = service.LoadCount;
        var session = new ProfileResetSession();
        saved.CurrentSessionName = "unsaved";
        await session.BeginAsync(ProfilePath, saved, token);
        var backup = session.BackupPath!;
        var before = await File.ReadAllBytesAsync(backup, token);
        if (contents is null) File.Delete(ProfilePath);
        else await File.WriteAllTextAsync(ProfilePath, contents, token);

        var preview = service.CreateDefaultProfile();
        preview.CurrentSessionName = "edited during preview";
        for (var retry = 0; retry < 2; retry++)
        {
            var error = await Record.ExceptionAsync(() =>
                session.LoadAsync(service, ProfilePath, profile => preview = profile, token));
            Assert.NotNull(error);
            Assert.NotNull(service.LastError);
            Assert.Equal(previousLoads, service.LoadCount);
            Assert.Equal("edited during preview", preview.CurrentSessionName);
            Assert.True(session.Pending);
            Assert.Equal(backup, session.BackupPath);
            Assert.Equal(before, await File.ReadAllBytesAsync(backup, token));
            Assert.False(await session.SaveAsync(() => service.SaveAsync(ProfilePath, preview, token)));
            if (contents is null) Assert.False(File.Exists(ProfilePath));
            else Assert.Equal(contents, await File.ReadAllTextAsync(ProfilePath, token));
        }

        await File.WriteAllBytesAsync(ProfilePath, original, token);
        await session.LoadAsync(service, ProfilePath, profile => preview = profile, token);
        Assert.Equal(string.Empty, preview.CurrentSessionName);
        Assert.False(session.Pending);
        Assert.True(await session.SaveAsync(() => service.SaveAsync(ProfilePath, preview, token)));
    }

    [Fact]
    public async Task JsonNullFallsBackAtStartupWithoutRecordingASuccessfulLoad()
    {
        var token = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(_directory);
        await File.WriteAllTextAsync(ProfilePath, "null", token);
        var service = new ProfileService();
        var fallback = await service.LoadAsync(ProfilePath, token);
        Assert.Equal(service.CreateDefaultProfile().Name, fallback.Name);
        Assert.Contains("Profile JSON was empty", service.LastError);
        Assert.False(service.HasLoadedProfile);
        Assert.Equal(0, service.LoadCount);
        Assert.Null(service.LastLoadTime);
        Assert.Equal("null", await File.ReadAllTextAsync(ProfilePath, token));
    }

    [Fact]
    public async Task CreationFailureIsNotASuccessfulLoadAndCannotDismissPreview()
    {
        var token = TestContext.Current.CancellationToken;
        var service = new ProfileService();
        var session = new ProfileResetSession();
        Directory.CreateDirectory(ProfilePath); // A directory blocks atomic creation of default.json.
        var fallback = await service.LoadAsync(ProfilePath, token);
        Assert.Contains("could not be created", service.LastError);
        Assert.False(service.HasLoadedProfile);
        Assert.Equal(0, service.LoadCount);
        await session.BeginAsync(ProfilePath, fallback, token);
        var backup = session.BackupPath;
        await Assert.ThrowsAsync<FileNotFoundException>(() =>
            session.LoadAsync(service, ProfilePath, _ => Assert.Fail("Applied defaults"), token));
        Assert.True(session.Pending);
        Assert.Equal(backup, session.BackupPath);
        Assert.False(await session.SaveAsync(() => throw new InvalidOperationException("Unexpected automatic save")));
    }

    [Fact]
    public async Task NormalizedSavedProfileReleasesGuardOnlyAfterApplicationSucceeds()
    {
        var token = TestContext.Current.CancellationToken;
        var service = new ProfileService();
        var session = new ProfileResetSession();
        await session.BeginAsync(ProfilePath, service.CreateDefaultProfile(), token);
        var backup = session.BackupPath;
        await File.WriteAllTextAsync(ProfilePath, """{"Name":"","CurrentSessionName":"restored"}""", token);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            session.LoadAsync(service, ProfilePath, _ => throw new InvalidOperationException("Apply failed"), token));
        Assert.Equal(backup, session.BackupPath);
        Assert.False(await session.SaveAsync(() => Task.CompletedTask));
        AppProfile? restored = null;
        await session.LoadAsync(service, ProfilePath, profile => restored = profile, token);
        Assert.NotNull(service.LastError);
        Assert.True(service.ProfileNormalizationCount > 0);
        Assert.Equal("restored", restored?.CurrentSessionName);
        Assert.False(session.Pending);
        Assert.True(await session.SaveAsync(() => Task.CompletedTask));
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }
}

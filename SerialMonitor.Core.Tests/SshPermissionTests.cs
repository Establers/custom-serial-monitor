using SerialMonitor.Ssh;

namespace SerialMonitor.Core.Tests;

public sealed partial class SshSessionTests
{
    [Theory]
    [InlineData("000", true)]
    [InlineData("075", true)]
    [InlineData("755", true)]
    [InlineData("777", true)]
    [InlineData("78", false)]
    [InlineData("875", false)]
    [InlineData(" 75", false)]
    [InlineData("0755", false)]
    [InlineData("u+x", false)]
    public void OnlyThreeOctalDigitsCanBeApplied(string text, bool valid) =>
        Assert.Equal(valid, SftpService.IsPermissionMode(text));

    [Fact(Skip = Skip, SkipUnless = nameof(Loopback))]
    public async Task ChangePermissionsVerifiesTheNewModeAndRejectsStaleSelections()
    {
        var token = Token;
        using var ssh = await SshSession.ConnectAsync(Target, Setting("PASSWORD"), Store, Accept, 80, 24, token);
        using var files = await ssh.OpenFilesAsync(token);
        var root = Directory.CreateDirectory(Path.Combine(Setting("ROOT"), "files", "permissions"));
        var path = Path.Combine(root.FullName, "sample.sh");
        await File.WriteAllTextAsync(path, "# test", token);
        async Task<RemoteEntry> Read() => (await files.ListAsync("/permissions", token)).Entries.Single(x => x.Name == "sample.sh");
        var selected = await Read();
        await Assert.ThrowsAsync<ArgumentException>(() => files.ChangePermissionsAsync(selected, "778", token));
        await files.ChangePermissionsAsync(selected, "751", token);
        Assert.Equal("751", (await Read()).Mode);
        Assert.Equal("# test", await File.ReadAllTextAsync(path, token));
        await Assert.ThrowsAsync<IOException>(() => files.ChangePermissionsAsync(selected, "700", token));
        var current = await Read();
        Assert.Equal("751", current.Mode);
        await File.AppendAllTextAsync(path, " edited", token);
        await Assert.ThrowsAsync<IOException>(() => files.ChangePermissionsAsync(current, "600", token));
        Assert.Equal("751", (await Read()).Mode);
        await files.ChangePermissionsAsync(await Read(), "075", token);
        Assert.Equal("075", (await Read()).Mode);
    }

    [Fact(Skip = Skip, SkipUnless = nameof(Loopback))]
    public async Task FolderPermissionsOnlyAffectTheSelectedDirectory()
    {
        var token = Token;
        using var ssh = await SshSession.ConnectAsync(Target, Setting("PASSWORD"), Store, Accept, 80, 24, token);
        using var files = await ssh.OpenFilesAsync(token);
        var folder = Directory.CreateDirectory(Path.Combine(Setting("ROOT"), "files", "permissions", "scripts"));
        await File.WriteAllTextAsync(Path.Combine(folder.FullName, "child"), "keep", token);
        var child = Assert.Single((await files.ListAsync("/permissions/scripts", token)).Entries);
        var selected = (await files.ListAsync("/permissions", token)).Entries.Single(x => x.Name == "scripts");
        await files.ChangePermissionsAsync(selected, "750", token);
        Assert.Equal("750", (await files.ListAsync("/permissions", token)).Entries.Single(x => x.Name == "scripts").Mode);
        Assert.Equal(child, Assert.Single((await files.ListAsync("/permissions/scripts", token)).Entries));
    }

    [Fact(Skip = Skip, SkipUnless = nameof(Loopback))]
    public async Task PermissionsRejectSpecialBitsAndDetectAnIgnoredChange()
    {
        var token = Token;
        using var ssh = await SshSession.ConnectAsync(Target, Setting("PASSWORD"), Store, Accept, 80, 24, token);
        using var files = await ssh.OpenFilesAsync(token);
        var root = Directory.CreateDirectory(Path.Combine(Setting("ROOT"), "files", "permissions"));
        foreach (var name in new[] { "special", "ignored" })
            await File.WriteAllTextAsync(Path.Combine(root.FullName, name), "test", token);
        var entries = (await files.ListAsync("/permissions", token)).Entries;
        var special = entries.Single(x => x.Name == "special");
        Assert.Equal("4644", special.Mode);
        await Assert.ThrowsAsync<IOException>(() => files.ChangePermissionsAsync(special, "700", token));
        await Assert.ThrowsAsync<IOException>(() =>
            files.ChangePermissionsAsync(entries.Single(x => x.Name == "ignored"), "711", token));
        Assert.Equal("4644", (await files.ListAsync("/permissions", token)).Entries.Single(x => x.Name == "special").Mode);
    }
}

using SerialMonitor.Ssh;

namespace SerialMonitor.WinUI.Tests;

public sealed class SshTabTextTests
{
    private static SshProfile Login(string host, int port = 22) => new("", host, port, "worker", null);

    [Theory]
    [InlineData("192.168.0.100", "…100", "worker@192.168.0.100")]
    [InlineData("asdasd.asd.bde.com", "asdasd", "worker@asdasd.asd.bde.com")]
    [InlineData("2001:db8::22", "…22", "worker@[2001:db8::22]")]
    [InlineData("board", "board", "worker@board")]
    [InlineData("board.local.", "board", "worker@board.local.")]
    public void DefaultPortHiddenOnlyInDisplayText(string host, string caption, string address)
    {
        var profile = Login(host);
        Assert.Equal(caption, SshTabText.Caption(profile, [profile]));
        Assert.Equal(address, profile.DisplayAddress());
        Assert.Equal(address + ":22", profile.Address);
    }

    [Theory]
    [InlineData("api.dev.example.com", "api.prod.example.com")]
    [InlineData("api.cluster.internal.dev.example.com", "api.cluster.internal.prod.example.com")]
    public void SharedDomainLabelsGiveWayToTheDifference(string first, string second)
    {
        var dev = Login(first);
        var prod = Login(second);
        SshProfile[] tabs = [dev, prod, dev];
        Assert.Equal("dev", SshTabText.Caption(dev, tabs));
        Assert.Equal("prod", SshTabText.Caption(prod, tabs));
        Assert.Equal("api", SshTabText.Caption(dev, [dev, prod with { Name = "배포" }]));
    }

    [Fact]
    public void SameHostCanBeDistinguishedByAccountOrPortAndRenamed()
    {
        var profile = Login("board.example.com");
        var alternate = profile with { Port = 2222 };
        Assert.Equal("worker", SshTabText.Caption(profile, [profile with { User = "admin" }]));
        Assert.Equal("board", SshTabText.Caption(profile, [alternate]));
        Assert.Equal(":2222", SshTabText.Caption(alternate, [profile]));
        Assert.Equal("worker@board.example.com:2222", alternate.DisplayAddress());
        Assert.Equal("개발서버", SshTabText.Caption(alternate with { Name = "개발서버" }, [profile]));
    }
}

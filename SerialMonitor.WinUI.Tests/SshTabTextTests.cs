using SerialMonitor.Ssh;

namespace SerialMonitor.WinUI.Tests;

public sealed class SshTabTextTests
{
    private static SshProfile Login(string host, int port = 22) => new("", host, port, "worker", null);

    [Theory]
    [InlineData("192.168.0.100", "worker@192.168.0.100")]
    [InlineData("api.dev.example.com", "worker@api.dev.example.com")]
    [InlineData("2001:db8::22", "worker@[2001:db8::22]")]
    [InlineData("board", "worker@board")]
    [InlineData("board.local.", "worker@board.local.")]
    public void UnnamedTabSuppliesTheEntireHostForLayout(string host, string address)
    {
        var profile = Login(host);
        Assert.Equal(host, SshTabText.Caption(profile));
        Assert.Equal(address, profile.DisplayAddress());
        Assert.Equal(address + ":22", profile.Address);
    }

    [Fact]
    public void CaptionOmitsAccountAndNonDefaultPortWhileTooltipKeepsBoth()
    {
        var profile = Login("127.0.0.1", 2222) with { User = "demo" };
        Assert.Equal("127.0.0.1", SshTabText.Caption(profile));
        Assert.Equal("demo@127.0.0.1:2222", profile.DisplayAddress());
        var named = profile with { Name = "개발서버" };
        Assert.Equal("개발서버", SshTabText.Caption(named));
        Assert.Equal(profile.Host, SshTabText.Caption(named with { Name = "" }));
    }
}

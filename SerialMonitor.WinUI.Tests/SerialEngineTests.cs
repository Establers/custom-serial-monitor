using System.Text.Json;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;

namespace SerialMonitor.WinUI.Tests;

public sealed class SerialEngineTests
{
    [Fact]
    public void OldSettingsDefaultToRjcpAndSelectionsReachBothPorts()
    {
        var settings = JsonSerializer.Deserialize<SerialSettings>("""{"PortName":"COM4"}""")!;
        Assert.Equal(SerialEngine.Rjcp, settings.Engine);
        using var defaultPort = SerialService.CreateSerialPort(settings, new());
        using var defaultBridge = SerialBridgeService.CreateVirtualPort("COM5", settings);
        Assert.IsType<BoundaryPreservingSerialPortStream>(defaultPort);
        Assert.IsAssignableFrom<RJCP.IO.Ports.SerialPortStream>(defaultBridge);

        settings.Engine = SerialEngine.Win32;
        using var direct = SerialService.CreateSerialPort(settings.Clone(), new());
        using var bridge = SerialBridgeService.CreateVirtualPort("COM5", settings);
        Assert.IsType<Win32SerialTransport>(direct);
        Assert.IsType<Win32SerialTransport>(bridge);
    }

    [Fact]
    public async Task EngineRoundTripsPerTabAndLastConnectionAndSurvivesDuplication()
    {
        var service = new ProfileService();
        var profile = service.CreateDefaultProfile();
        var tab = SerialTabSettings.Capture(profile);
        tab.Serial.PortName = "COM4";
        tab.Serial.Engine = SerialEngine.Win32;
        tab.LastConnection = tab.Serial.Clone();
        var other = SerialTabSettings.Capture(profile);
        other.Serial.Engine = (SerialEngine)999;
        profile.SerialTabs = [tab, other];
        var path = Path.Combine(Path.GetTempPath(), "SerialMonitor.WinUI.Tests", Guid.NewGuid().ToString("N"), "tabs.json");
        var token = TestContext.Current.CancellationToken;
        try
        {
            await service.SaveAsync(path, profile, token);
            var loaded = await new ProfileService().LoadExistingAsync(path, token);
            var restored = loaded.SerialTabs![0];
            var expanded = restored.Expand(loaded);
            Assert.Equal(SerialEngine.Win32, expanded.SerialSettings.Engine);
            Assert.Equal(SerialEngine.Win32, expanded.LastSuccessfulSerialSettings!.Engine);
            Assert.Equal(SerialEngine.Rjcp, loaded.SerialTabs[1].Serial.Engine);
            var duplicate = SerialTabSettings.Capture(expanded);
            duplicate.PrepareDuplicate();
            Assert.Equal(SerialEngine.Win32, duplicate.Serial.Engine);
            Assert.Null(duplicate.LastConnection);
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    [Theory]
    [InlineData("COM1", true)]
    [InlineData("com212", true)]
    [InlineData(@"\\.\COM2", false)]
    [InlineData("COM4/other", false)]
    [InlineData("PhysicalDrive0", false)]
    [InlineData("COM3\0", false)]
    [InlineData("", false)]
    public void Win32OnlyAcceptsSerialDeviceNames(string name, bool valid) =>
        Assert.Equal(valid, Win32SerialIo.IsPortName(name));

    [Fact]
    public void BothReceiveOverflowCodesIndicateLossAndPreserveOtherErrors()
    {
        Assert.Equal(SerialLineError.Overrun, Win32SerialTransport.DecodeErrors(1));
        Assert.Equal(SerialLineError.Overrun | SerialLineError.Frame | SerialLineError.RXParity,
            Win32SerialTransport.DecodeErrors(2 | 4 | 8));
    }

    [Fact]
    public async Task FailedWin32OpenDoesNotFallbackAndMockRemainsUsable()
    {
        await using var service = new SerialService();
        var token = TestContext.Current.CancellationToken;
        var settings = new SerialSettings { PortName = "invalid/path", Engine = SerialEngine.Win32 };
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.ConnectAsync(settings, new(), token));
        Assert.IsType<ArgumentException>(error.InnerException);
        Assert.Equal(SerialConnectionState.Faulted, service.ConnectionState);
        settings.PortName = "MOCK";
        await service.ConnectAsync(settings, new(), token);
        Assert.True(service.IsConnected);
        await service.DisconnectAsync(token);
    }
}

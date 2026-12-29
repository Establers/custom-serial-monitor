using System.Text.Json;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;

namespace SerialMonitor.WinUI.Tests;

public sealed class SerialEngineTests
{
    [Theory]
    [InlineData(417, 16384, false)]
    [InlineData(13107, 16384, false)]
    [InlineData(13108, 16384, true)]
    [InlineData(800, 1000, true)]
    [InlineData(4096, 0, false)]
    public void PressureUsesReportedDriverCapacity(int bytes, int capacity, bool expected) =>
        Assert.Equal(expected, Win32SerialTransport.UnderPressure((uint)bytes, (uint)capacity));

    [Theory]
    [InlineData(1, true)]
    [InlineData(50, true)]
    [InlineData(87, true)]
    [InlineData(120, true)]
    [InlineData(5, false)]
    [InlineData(6, false)]
    [InlineData(1167, false)]
    public void PollingOnlyReplacesUnsupportedOperations(int code, bool expected) =>
        Assert.Equal(expected, Win32SerialIo.Unsupported(code));

    [Theory]
    [InlineData("Rjcp")]
    [InlineData("Win32")]
    public async Task OldEnginePreferenceIsIgnoredAndPortSettingsSurvive(string engine)
    {
        var path = Path.Combine(Path.GetTempPath(), "SerialMonitor.WinUI.Tests", Guid.NewGuid().ToString("N"), "tabs.json");
        var service = new ProfileService();
        var profile = service.CreateDefaultProfile();
        profile.SerialSettings.PortName = "COM4";
        profile.SerialSettings.BaudRate = 57600;
        profile.LastSuccessfulSerialSettings = profile.SerialSettings.Clone();
        profile.SerialTabs = [SerialTabSettings.Capture(profile)];
        var token = TestContext.Current.CancellationToken;
        try
        {
            await service.SaveAsync(path, profile, token);
            var json = await File.ReadAllTextAsync(path, token);
            var legacy = json.Replace("\"PortName\":", $"\"Engine\": \"{engine}\", \"PortName\":");
            Assert.NotEqual(json, legacy);
            await File.WriteAllTextAsync(path, legacy, token);
            var loaded = await new ProfileService().LoadExistingAsync(path, token);
            var tab = Assert.Single(loaded.SerialTabs!);
            Assert.Equal("COM4", tab.Serial.PortName);
            Assert.Equal(57600, tab.LastConnection!.BaudRate);
            using var main = SerialService.CreateSerialPort(tab.Serial, new());
            using var bridge = SerialBridgeService.CreateVirtualPort("COM5", tab.Serial);
            Assert.IsType<Win32SerialTransport>(main);
            Assert.IsType<Win32SerialTransport>(bridge);
            Assert.DoesNotContain("\"Engine\"", JsonSerializer.Serialize(loaded.SerialSettings));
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
        var settings = new SerialSettings { PortName = "invalid/path" };
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.ConnectAsync(settings, new(), token));
        Assert.IsType<ArgumentException>(error.InnerException);
        Assert.Equal(SerialConnectionState.Faulted, service.ConnectionState);
        settings.PortName = "MOCK";
        await service.ConnectAsync(settings, new(), token);
        Assert.True(service.IsConnected);
        await service.DisconnectAsync(token);
    }
}

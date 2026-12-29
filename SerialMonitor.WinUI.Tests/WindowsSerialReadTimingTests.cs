using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;

namespace SerialMonitor.WinUI.Tests;

public sealed class WindowsSerialReadTimingTests
{
    [Theory]
    [InlineData(115200, 480)]
    [InlineData(9600, 40)]
    [InlineData(1200, 5)]
    [InlineData(110, 1)]
    public void IntervalReadLimitsContinuousDeliveryWithoutChangingImmediateDrain(int baud, int expected)
    {
        Assert.Equal(expected, Win32SerialTransport.ReadLimit(100, baud, 65536));
        Assert.Equal(65536, Win32SerialTransport.ReadLimit(0, baud, 65536));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(17)]
    [InlineData(100)]
    [InlineData(999)]
    [InlineData(5000)]
    public void HexMode_AppliesExactProfileInterval(int timeoutMs)
    {
        var interval = Win32SerialTransport.ReadInterval(new SerialReceiveOptions
            {
                UseNativeIdleTimeout = true,
                IdleTimeoutMs = timeoutMs
            });

        Assert.Equal(timeoutMs, interval);
    }

    [Fact]
    public void TerminalMode_UsesImmediateDrainRegardlessOfSavedHexTimeout()
    {
        var interval = Win32SerialTransport.ReadInterval(new SerialReceiveOptions
            {
                UseNativeIdleTimeout = false,
                IdleTimeoutMs = 437
            });

        Assert.Equal(Timeout.Infinite, interval);
    }

}

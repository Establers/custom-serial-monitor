using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;
using SerialMonitor.WinUI.ViewModels;

namespace SerialMonitor.WinUI.Tests;

public sealed class SerialLogSourceTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    [Theory]
    [InlineData("COM3", "MOCK", RxDisplayMode.Hex, 0)]
    [InlineData("COM3", "MOCK", RxDisplayMode.Terminal, 0)]
    [InlineData("MOCK", "COM3", RxDisplayMode.Hex, 23456789)]
    [InlineData("MOCK", "COM3", RxDisplayMode.Terminal, 23456789)]
    public async Task SequenceVerificationFollowsTheLogSourceEvenDuringDrain(
        string sourcePort, string selectedPort, RxDisplayMode mode, long expectedLastSequence)
    {
        var token = TestContext.Current.CancellationToken;
        var input = Channel.CreateBounded<ReceivedByteChunk>(1);
        var pipeline = new LogPipeline(new EncodingDecoder(), new LineParser());
        pipeline.ConfigureRxDisplay(mode, 1);
        // A real F103RB frame fragment starts with ASCII "23456789 " followed by binary data.
        byte[] bytes = [0x32, 0x33, 0x34, 0x35, 0x36, 0x37, 0x38, 0x39, 0x20, 0xD8, 0xA5, 0x5A, 0x90, 0x0A];
        Assert.True(input.Writer.TryWrite(ReceivedByteChunk.Capture(bytes)));
        input.Writer.Complete();
        await pipeline.StartAsync(input.Reader, new SerialSettings { PortName = sourcePort }, token);
        await pipeline.DrainAsync(token);

        // Isolate the real observer from window creation and COM access. Pausing
        // the view leaves both event delivery and sequence verification active.
        await using var serial = new SerialService();
        await using var detector = new EventDetector { CaptureEventDetails = false };
        var matchMode = mode == RxDisplayMode.Hex ? LogRuleMatchMode.Hex : LogRuleMatchMode.Terminal;
        var rule = new EventRule { Keyword = mode == RxDisplayMode.Hex ? "32 33 34" : "234", Mode = matchMode };
        await detector.StartAsync(new[] { rule }, new(), token);
        detector.UpdateRuleMode(matchMode);
        var pause = new ViewPauseStateMachine();
        pause.BeginPause();
        var model = CreateModel(sourcePort, selectedPort);
        Set(model, "_logPipeline", pipeline);
        Set(model, "_serialService", serial);
        Set(model, "_eventDetector", detector);
        Set(model, "_viewPauseGate", new object());
        Set(model, "_viewPause", pause);
        Set(model, "_currentLogSettings", new LogSettings { FileLoggingEnabled = false });
        Set(model, "_currentUiSettings", new UiSettings());
        // Make the candidate the next expected number to exercise the counter
        // without needing a dispatcher for a missing-sequence notification.
        Set(model, "_mockExpectedSequence", 23456789L);
        var observer = typeof(MainViewModel).GetMethod("StartLogObserver", Private)!;
        await ((Task)observer.Invoke(model, [sourcePort])!).WaitAsync(token);
        await detector.StopAsync(token);
        Assert.Equal(expectedLastSequence, model.MockLastParsedSequence);
        Assert.Equal(1, detector.Statistics.Total);
        Assert.True(pause.TotalOmittedFromView > 0);
    }

    [Theory]
    [InlineData("COM3", "MOCK", 0)]
    [InlineData("MOCK", "COM3", 7)]
    public void PreviousMockLossDoesNotFollowTheSelectorToAnotherConnection(
        string port, string selectedPort, long expected)
    {
        var model = CreateModel(port, selectedPort);
        Set(model, "_mockMissingSequenceCount", 7L);
        Assert.Equal(expected, model.RecordedRxDropCount);
    }

    private static MainViewModel CreateModel(string port, string selectedPort)
    {
        var model = (MainViewModel)RuntimeHelpers.GetUninitializedObject(typeof(MainViewModel));
        Set(model, "_lastSuccessfulSerialSettings", new SerialSettings { PortName = port });
        Set(model, "_selectedPort", selectedPort);
        Set(model, "_isConnected", true);
        return model;
    }

    private static void Set(MainViewModel model, string field, object value) =>
        typeof(MainViewModel).GetField(field, Private)!.SetValue(model, value);
}

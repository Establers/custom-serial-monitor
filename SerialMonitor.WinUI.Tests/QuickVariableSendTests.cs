using System.Reflection;
using System.Runtime.CompilerServices;
using SerialMonitor.Core.Automation;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;
using SerialMonitor.WinUI.ViewModels;

namespace SerialMonitor.WinUI.Tests;

public sealed class QuickVariableSendTests
{
    [Theory]
    [InlineData("cancel")]
    [InlineData("generation")]
    [InlineData("tabMode")]
    [InlineData("command")]
    [InlineData("disconnect")]
    [InlineData("port")]
    [InlineData("ending")]
    [InlineData("invalid")]
    [InlineData("error")]
    [InlineData("closing")]
    public async Task CancelOrStalePromptNeverWrites(string change)
    {
        await using var bridge = new SerialBridgeService();
        var (vm, writer, cmd) = Setup(bridge);
        string? observedPort = null;
        var prompts = 0;
        vm.PromptQuickCommandAsync = request =>
        {
            prompts++;
            observedPort = request.Port;
            switch (change)
            {
                case "cancel": return Task.FromResult<string[]?>(null);
                case "generation": writer.Session++; break;
                case "tabMode": Set(vm, "_currentUiSettings", new UiSettings { TxSendMode = TxSendMode.Hex }); break;
                case "command": vm.Commands.SavedCommands[0] = MainViewModel.CloneTxCommand(cmd); break;
                case "disconnect": Set(vm, "_isConnected", false); break;
                case "port": Set(vm, "_selectedPort", "COM9"); break;
                case "ending": Set(vm, "_selectedTxLineEnding", TxLineEndingMode.Lf); break;
                case "invalid": return Task.FromResult<string[]?>([""]);
                case "error": throw new InvalidOperationException("dialog unavailable");
                case "closing": Set(vm, "_shutdownStarted", 1); break;
            }
            return Task.FromResult<string[]?>(["1500"]);
        };
        Assert.True(await vm.SendSavedCommandShortcutAsync("Ctrl+1"));
        Assert.Equal(1, prompts);
        Assert.Equal("COM18", observedPort);
        Assert.Empty(writer.Writes);
    }

    [Theory]
    [InlineData(false, "set fan {RPM}", "1500", "7365742066616E20313530300D0A")]
    [InlineData(true, "AA {id} FF", "01 02", "AA0102FF")]
    public async Task ConcurrentButtonAndShortcutSendOnlyOneConfirmedPayload(bool hex, string source, string value, string bytes)
    {
        await using var bridge = new SerialBridgeService();
        var (vm, writer, cmd) = Setup(bridge);
        cmd.CommandText = source;
        if (hex) cmd.TxMode = TxSendMode.Hex;
        var answer = new TaskCompletionSource<string[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var prompts = 0;
        vm.PromptQuickCommandAsync = _ => { prompts++; return answer.Task; };
        using var stop = new CancellationTokenSource();
        writer.Stop = stop;
        var button = vm.SendQuickCommandAsync(cmd, stop.Token);
        await vm.SendSavedCommandShortcutAsync("Ctrl+1");
        Assert.Equal(1, prompts);
        Assert.Empty(writer.Writes);
        answer.SetResult([value]);
        // The recording service cancels immediately after observing the write boundary.
        await button;
        var write = Assert.Single(writer.Writes);
        Assert.Equal(Convert.FromHexString(bytes), write.Bytes);
        Assert.Equal(42, write.Session);
        Assert.Equal(source, cmd.CommandText);
        Assert.True(cmd.UseVariables);
    }

    private static (MainViewModel, Writer, TxCommand) Setup(SerialBridgeService bridge)
    {
        var vm = (MainViewModel)RuntimeHelpers.GetUninitializedObject(typeof(MainViewModel));
        var serial = DispatchProxy.Create<ISerialService, Writer>();
        Set(vm, "_serialService", serial);
        Set(vm, "_bridgeService", bridge);
        Set(vm, "_automationControl", new AutomationControlGate());
        Set(vm, "_isConnected", true);
        Set(vm, "_selectedPort", "COM18");
        Set(vm, "_currentUiSettings", new UiSettings { TxSendMode = TxSendMode.Terminal });
        Set(vm, "_selectedTxLineEnding", TxLineEndingMode.Crlf);
        var cmds = new CommandViewModel();
        var cmd = new TxCommand("speed", "set fan {RPM}") { UseVariables = true, OptionalShortcut = "Ctrl+1" };
        cmds.SavedCommands.Add(cmd);
        Set(vm, "<Commands>k__BackingField", cmds);
        return (vm, (Writer)serial, cmd);
    }

    private static void Set(object model, string field, object value) =>
        model.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(model, value);

    public class Writer : DispatchProxy
    {
        public long Session = 42;
        public CancellationTokenSource? Stop;
        public readonly List<(byte[] Bytes, long Session)> Writes = [];
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            switch (method!.Name)
            {
                case "get_ReceiveSessionGeneration": return Session;
                case "get_IsConnected": return true;
                case "SendSessionBytesAsync":
                    Writes.Add(((byte[])args![0]!, (long)args[2]!));
                    Stop?.Cancel();
                    return Task.FromCanceled((CancellationToken)args[3]!);
                default: throw new InvalidOperationException("Unexpected serial call " + method.Name);
            }
        }
    }
}

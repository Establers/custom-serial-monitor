using System.Text;
using System.Text.Json;
using SerialMonitor.Cli;
using SerialMonitor.Core.Automation;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;
using SerialMonitor.WinUI.ViewModels;

namespace SerialMonitor.WinUI.Tests;

public sealed class AutomationQuickCommandTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static JsonElement Args(object args) => JsonSerializer.SerializeToElement(args, AutomationJson.Options);
    private static AutomationQuickCommands Library(TxCommand[] commands, TxSendMode mode = TxSendMode.Terminal) =>
        new(commands, mode, TxLineEndingMode.Crlf);
    private static AutomationQuickCommands.Plan Apply(TxCommand[] commands, string changes, bool dryRun = false)
    {
        var args = Args(new { changes = JsonSerializer.Deserialize<JsonElement>(changes), dryRun });
        AutomationArguments.Validate("command_apply", args);
        return Library(commands).Prepare(args, Token);
    }

    [Fact]
    public async Task MixedBatchPersistsStableModesAndExactPayloadEvenWhenTheTabChanges()
    {
        const string batch = """
            [{"op":"add","name":"Status","group":"Sensor","command":"  한글\t ","txMode":"text","lineEnding":"lf","shortcut":" ctrl + 1 "},
             {"op":"add","name":"Packet","command":" 0x00, AA FF ","txMode":"hex","group":"Sensor"}]
            """;
        var plan = Apply([], batch);
        Assert.True(plan.Save);
        Assert.False(Apply(plan.Commands.ToArray(), batch).Save);
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var service = new ProfileService();
            var path = Path.Combine(root.FullName, "test.json");
            var profile = await service.LoadAsync(path, Token);
            profile.SavedCommands = plan.Commands;
            await service.SaveLibraryChangeAsync(path, profile, Token);
            var saved = (await service.LoadExistingAsync(path, Token)).SavedCommands.ToArray();
            Assert.Equal(plan.Commands.Select(c => c.LibraryId), saved.Select(c => c.LibraryId));
            Assert.Equal("Ctrl+1", saved[0].OptionalShortcut);
            Assert.Equal("Sensor", saved[0].Group);
            Assert.Equal("  한글\t ", saved[0].CommandText);
            Assert.Equal(" 0x00, AA FF ", saved[1].CommandText);
            foreach (var tabMode in new[] { TxSendMode.Terminal, TxSendMode.Hex })
            {
                var library = Library(saved, tabMode);
                var page = library.Page(Args(new { group = "sensor", mode = "hex" }), Token);
                var frame = Assert.Single(page.Commands);
                Assert.Equal("none", frame.LineEnding);
                Assert.Equal("hex", frame.StoredTxMode);
                Assert.Equal(saved[1].LibraryId, frame.Id);
                var cmd = library.Resolve(Args(new { name = "status", page.Revision }), Token);
                Assert.Equal("text", cmd.TxMode);
                Assert.Equal("lf", cmd.LineEnding);
                Assert.Equal(Encoding.UTF8.GetBytes("  한글\t \n"),
                    TxPayloadEncoder.Encode(cmd.Command, saved[0].TxMode ?? tabMode, saved[0].LineEndingMode!.Value));
                Assert.Equal(new byte[] { 0, 0xaa, 0xff },
                    TxPayloadEncoder.Encode(frame.Command, saved[1].TxMode ?? tabMode, TxLineEndingMode.Crlf));
            }
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void LegacyCommandsKeepGlobalDefaultsAndAStaleReviewCannotSend()
    {
        TxCommand[] commands = [new("Payload", "41 42")];
        var text = Library(commands).Page(Args(new { }), Token);
        Assert.Equal("global", text.Commands[0].StoredTxMode);
        Assert.Equal("global", text.Commands[0].StoredLineEnding);
        Assert.Equal("crlf", text.Commands[0].LineEnding);
        var hex = Library(commands, TxSendMode.Hex);
        var selection = Args(new { text.Revision, name = "Payload" });
        Assert.Equal("command_conflict", Assert.Throws<AutomationException>(() => hex.Resolve(selection, Token)).Code);
        commands[0].CommandText = "GG";
        Assert.Equal("command_conflict", Assert.Throws<AutomationException>(() => Library(commands).Resolve(selection, Token)).Code);
        Assert.Throws<AutomationException>(() => hex.Resolve(Args(new { name = "Payload", hex.Page(Args(new { }), Token).Revision }), Token));
    }

    [Fact]
    public void PatchByStableIdPreservesTheOtherFieldsAndAllowsShortcutSwaps()
    {
        TxCommand[] source = [new("same", "status") { Group = "A", OptionalShortcut = "Ctrl+1" },
            new("same", "AA 55") { TxMode = TxSendMode.Hex, OptionalShortcut = "Ctrl+2" }];
        Assert.Equal("command_ambiguous", Assert.Throws<AutomationException>(() =>
            Apply(source, """[{"op":"delete","name":"SAME"}]""")).Code);
        var changes = $$"""
            [{"op":"update","id":"{{source[0].LibraryId}}","shortcut":"Ctrl+2","rename":"new"},
             {"op":"update","id":"{{source[1].LibraryId}}","shortcut":"Ctrl+1"}]
            """;
        var preview = Apply(source, changes, true);
        Assert.False(preview.Save);
        Assert.Equal("same", source[0].Name);
        var plan = Apply(source, changes);
        Assert.Equal("new", plan.Commands[0].Name);
        Assert.Equal("A", plan.Commands[0].Group);
        Assert.Equal("status", plan.Commands[0].CommandText);
        Assert.Equal(source[0].LibraryId, plan.Commands[0].LibraryId);
        Assert.Equal("Ctrl+2", plan.Commands[0].OptionalShortcut);
        Assert.Null(plan.Commands[0].TxMode);
        var edited = Apply(plan.Commands.ToArray(), """
            [{"op":"update","name":"new","shortcut":"","group":""},{"op":"delete","name":"same"}]
            """);
        var remaining = Assert.Single(edited.Commands);
        Assert.Null(remaining.Group);
        Assert.Null(remaining.OptionalShortcut);
    }

    [Theory]
    [InlineData("""{"op":"add","name":"x","txMode":"hex","command":"0Z"}""")]
    [InlineData("""{"op":"add","name":"x","txMode":"hex","command":"??"}""")]
    [InlineData("""{"op":"add","name":"x","txMode":"text","command":"a","shortcut":"Ctrl+F"}""")]
    [InlineData("""{"op":"add","name":"x","txMode":"text","command":"a","shortcut":"Ctrl+1"}""")]
    [InlineData("""{"op":"delete","name":"a"}""")]
    public void InvalidBatchDoesNotModifyAnyCommand(string second)
    {
        var original = new TxCommand("a", "a") { OptionalShortcut = "Ctrl+1" };
        Assert.Throws<AutomationException>(() => Apply([original], """[{"op":"update","name":"a","rename":"b"},""" + second + "]"));
        Assert.Equal("a", original.Name);
    }

    [Fact]
    public void BundledQuickExamplePreviewsTwoTerminalCommandsAndOneHexCommand()
    {
        var request = CliQuickInput.Parse(["apply", "--file",
            Path.Combine(AppContext.BaseDirectory, "docs", "quick_commands_example.json"), "--dry-run"]);
        AutomationArguments.Validate(request.Operation, request.Arguments);
        var plan = Library([]).Prepare(request.Arguments, Token);
        Assert.False(plan.Save);
        Assert.Equal(2, plan.Commands.Count(c => c.TxMode == TxSendMode.Terminal));
        Assert.Single(plan.Commands, c => c.TxMode == TxSendMode.Hex);
        Assert.All(plan.Commands, c => Assert.Null(c.OptionalShortcut));
    }

    [Fact]
    public void TwoHundredCommandsCanBeAddedAndRemovedTogether()
    {
        var names = Enumerable.Range(0, 200).Select(i => "cmd" + i);
        var plan = Apply([], JsonSerializer.Serialize(names.Select(name => new { op = "add", name, command = name, txMode = "text" })));
        Assert.Equal(200, plan.Commands.Count);
        var deletes = plan.Commands.Select(c => new { op = "delete", id = c.LibraryId });
        Assert.Empty(Apply(plan.Commands.ToArray(), JsonSerializer.Serialize(deletes)).Commands);
    }
}

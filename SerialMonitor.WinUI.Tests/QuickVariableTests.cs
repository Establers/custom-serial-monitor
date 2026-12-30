using System.Text;
using System.Text.Json;
using SerialMonitor.Core.Automation;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;
using SerialMonitor.WinUI.ViewModels;

namespace SerialMonitor.WinUI.Tests;

public sealed class QuickVariableTests
{
    private sealed class LegacyCommand
    {
        public string CommandText { get; set; } = "";
    }

    [Theory]
    [InlineData("set fan {RPM}", TxSendMode.Terminal)]
    [InlineData("AA {ID} FF", TxSendMode.Hex)]
    public void OlderReadersNeverSeeAnInteractiveCommandAsSendableText(string text, TxSendMode mode)
    {
        var id = Guid.NewGuid();
        var old = JsonSerializer.Serialize(new { LibraryId = id, Name = "Fan", CommandText = text,
            UseVariables = true, TxMode = mode, Group = "Bench", OptionalShortcut = "Ctrl+1" });
        var command = JsonSerializer.Deserialize<TxCommand>(old)!;
        Assert.True(command.UseVariables);
        Assert.Equal(text, command.CommandText);
        var json = JsonSerializer.Serialize(command);
        Assert.Empty(JsonSerializer.Deserialize<LegacyCommand>(json)!.CommandText);
        var restored = JsonSerializer.Deserialize<TxCommand>(json)!;
        Assert.Equal(id, restored.LibraryId);
        Assert.True(AutomationQuickCommands.Same(command, restored));
        Assert.Equal(text, JsonSerializer.Deserialize<LegacyCommand>(
            JsonSerializer.Serialize(new TxCommand("literal", text)))!.CommandText);
    }

    [Fact]
    public void TemplateFieldCannotBeDowngradedByAnExplicitFalseFlagOrASecondPayload()
    {
        foreach (var json in new[] {
            """{"CommandTemplate":"fan {RPM}","UseVariables":false,"CommandText":"other"}""",
            """{"CommandText":"other","UseVariables":false,"CommandTemplate":"fan {RPM}"}""" })
        {
            var item = JsonSerializer.Deserialize<TxCommand>(json)!;
            Assert.True(item.UseVariables);
            Assert.Equal("fan {RPM}", item.CommandText);
        }
    }

    [Fact]
    public void QuickListKeepsTemplatesOutOfReplayFieldsAndTracksTemplateEdits()
    {
        var token = TestContext.Current.CancellationToken;
        var item = new TxCommand("fan", "set fan {rpm}") { UseVariables = true };
        var fixedCommand = new TxCommand("json", "  {literal} ");
        var library = new AutomationQuickCommands([item, fixedCommand], TxSendMode.Terminal, TxLineEndingMode.Crlf);
        var args = JsonSerializer.SerializeToElement(new { });
        var page = library.Page(args, token);
        var entries = JsonSerializer.SerializeToElement(page, AutomationJson.Options).GetProperty("commands");
        Assert.True(entries[0].GetProperty("requiresInput").GetBoolean());
        Assert.Equal("", entries[0].String("command"));
        Assert.Equal(item.CommandText, entries[0].String("template"));
        Assert.Equal(fixedCommand.CommandText, entries[1].String("command"));
        Assert.False(entries[1].TryGetProperty("template", out _));
        Assert.False(entries[1].TryGetProperty("requiresInput", out _));
        var replay = JsonSerializer.SerializeToElement(new {
            command = entries[0].String("command"), txMode = "text", lineEnding = "crlf" });
        Assert.Throws<AutomationException>(() => AutomationArguments.Validate("send_and_capture", replay));
        var edit = JsonSerializer.SerializeToElement(new { revision = page.Revision, dryRun = true,
            changes = new[] { new { op = "update", id = item.LibraryId, rename = "PWM" } } });
        var plan = library.Prepare(edit, token);
        Assert.True(plan.Commands[0].UseVariables);
        var result = JsonSerializer.SerializeToElement(plan.Reply(), AutomationJson.Options);
        Assert.True(result.GetProperty("results")[0].GetProperty("requiresInput").GetBoolean());
        item.CommandText = "set fan {speed}";
        Assert.NotEqual(page.Revision, library.Page(args, token).Revision);
        Assert.Equal("command_conflict", Assert.Throws<AutomationException>(() => library.Prepare(edit, token)).Code);
    }

    private static QuickCommandTemplate Parse(string text, TxSendMode mode = TxSendMode.Terminal)
    {
        Assert.True(QuickCommandTemplate.TryParse(text, mode, out var template, out var error), error.ToString());
        return template!;
    }

    [Fact]
    public void TextPreservesSpacingEscapesAndDoesNotRecursivelyExpandValues()
    {
        var template = Parse("  {{cmd}} {속도} {id}/{속도}\t ");
        Assert.Equal(new[] { "속도", "id" }, template.Names);
        Assert.True(template.TryExpand([" 15 ", "{속도}"], out var text, out _));
        Assert.Equal("  {cmd}  15  {속도}/ 15 \t ", text);
        Assert.Equal(Encoding.UTF8.GetBytes(text + "\r\n"), TxPayloadEncoder.Encode(text, TxSendMode.Terminal, TxLineEndingMode.Crlf));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("{}")]
    [InlineData("set {a")]
    [InlineData("{a}}")]
    [InlineData("{a{b}}")]
    [InlineData("{9x}")]
    [InlineData("{A B}")]
    [InlineData("{a}{b}{c}{d}{e}{f}{g}{h}{i}")]
    public void MalformedOrUnboundedTemplatesAreRejected(string text) =>
        Assert.False(QuickCommandTemplate.TryParse(text, TxSendMode.Terminal, out _, out _));

    [Theory]
    [InlineData("AA {ID} 0G")]
    [InlineData("AA {ID} 3")]
    [InlineData("AA {ID}FF")]
    [InlineData("A{ID}")]
    public void HexRequiresWholeBytesAndSeparateFields(string text) =>
        Assert.False(QuickCommandTemplate.TryParse(text, TxSendMode.Hex, out _, out _));

    [Fact]
    public void HexCanInsertSeveralBytesAndIgnoresLineEnding()
    {
        var template = Parse("AA 55 {ID} 03 {DATA} {ID} FF", TxSendMode.Hex);
        Assert.True(template.TryExpand(["0x01", "00 ab,ff"], out var text, out _));
        Assert.Equal(Convert.FromHexString("AA55010300ABFF01FF"), TxPayloadEncoder.Encode(text, TxSendMode.Hex, TxLineEndingMode.Crlf));
        foreach (var invalid in new[] { "", " ", ",,", "1", "GG", "000", "{ID}", "01\n02", "0x", "A 0" })
            Assert.False(template.TryExpand(["01", invalid], out _, out _));
    }

    [Fact]
    public void WrongCountHugeExpansionAndInvalidInputFailClosed()
    {
        var template = Parse("{x}");
        foreach (var bad in new[] { "  ", "\0", "x\n", "x\r", "a\u2028b", "a\u2029b", "\ud800", new string('a', 257) })
            Assert.False(template.TryExpand([bad], out _, out _));
        Assert.False(template.TryExpand([], out _, out _));
        Assert.False(template.TryExpand(["x", "y"], out _, out _));
        Assert.False(QuickCommandTemplate.TryParse(new string('a', 16382) + "{x}", TxSendMode.Terminal, out _, out _));
        var repeated = Parse(string.Concat(Enumerable.Repeat("{x}", 65)));
        Assert.False(repeated.TryExpand([new string('z', 256)], out _, out _));
        Assert.True(repeated.TryExpand(["z"], out var text, out _));
        Assert.Equal(new string('z', 65), text);
    }

    [Fact]
    public async Task OptInSurvivesSharedCopyAndProfileRoundTripAndLeavesOldBracesAlone()
    {
        var token = TestContext.Current.CancellationToken;
        var original = new TxCommand("fan", "AA {ID}") { UseVariables = true, TxMode = TxSendMode.Hex };
        Assert.True(MainViewModel.TryNormalizeSavedCommand(original, out var saved, out _));
        Assert.True(MainViewModel.CloneTxCommand(saved).UseVariables);
        Assert.Equal(TxLineEndingMode.None, saved.LineEndingMode);
        Assert.False(MainViewModel.TryNormalizeSavedCommand(new("bad", "no variables") { UseVariables = true }, out _, out _));
        var literal = new TxCommand("json", "{\"key\":\"{value}\"}");
        Assert.DoesNotContain("UseVariables", JsonSerializer.Serialize(literal));
        Assert.True(MainViewModel.TryNormalizeSavedCommand(literal, out var normalized, out _));
        Assert.False(normalized.UseVariables);
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var service = new ProfileService();
            var path = Path.Combine(root.FullName, "quick.json");
            var profile = await service.LoadAsync(path, token);
            profile.SavedCommands = [original, literal];
            await service.SaveLibraryChangeAsync(path, profile, token);
            using var disk = JsonDocument.Parse(await File.ReadAllTextAsync(path, token));
            var rows = disk.RootElement.GetProperty("SavedCommands");
            Assert.Equal(original.CommandText, rows[0].GetProperty("CommandTemplate").GetString());
            Assert.False(rows[0].TryGetProperty("CommandText", out _));
            Assert.Equal(literal.CommandText, rows[1].GetProperty("CommandText").GetString());
            var commands = (await service.LoadExistingAsync(path, token)).SavedCommands;
            Assert.True(commands[0].UseVariables);
            Assert.Equal(original.CommandText, commands[0].CommandText);
            Assert.False(commands[1].UseVariables);
            Assert.Equal(literal.CommandText, commands[1].CommandText);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void RepeatedHexExpansionOnlyAllocatesTheResultString()
    {
        var template = Parse("AA {id} 03 {value} {id} FF", TxSendMode.Hex);
        string[] values = ["01", "00 64"];
        Assert.True(template.TryExpand(values, out _, out _));
        var start = GC.GetAllocatedBytesForCurrentThread();
        var matches = 0;
        for (var i = 0; i < 10_000; i++)
            if (template.TryExpand(values, out var result, out _) && result == "AA 01 03 00 64 01 FF") matches++;
        var bytes = GC.GetAllocatedBytesForCurrentThread() - start;
        TestContext.Current.TestOutputHelper?.WriteLine($"10,000 HEX expansions allocated {bytes} bytes");
        Assert.Equal(10_000, matches);
        Assert.True(bytes < 800_000, $"Allocated {bytes} bytes during 10,000 expansions");
    }

    [Fact]
    public void AutomationCannotTransmitTemplatesAndRevisionTracksOptIn()
    {
        var token = TestContext.Current.CancellationToken;
        var args = JsonSerializer.SerializeToElement(new { name = "fan" });
        var item = new TxCommand("fan", "set fan {rpm}");
        var commands = new AutomationQuickCommands([item], TxSendMode.Terminal, TxLineEndingMode.Crlf);
        var before = commands.Page(args, token);
        Assert.Equal(item.CommandText, commands.Resolve(args, token).Command);
        var clone = MainViewModel.CloneTxCommand(item);
        item.UseVariables = true;
        Assert.False(AutomationQuickCommands.Same(item, clone));
        var after = commands.Page(args, token);
        Assert.NotEqual(before.Revision, after.Revision);
        Assert.True(Assert.Single(after.Commands).RequiresInput);
        Assert.Equal("command_requires_input", Assert.Throws<AutomationException>(() => commands.Resolve(args, token)).Code);
    }
}

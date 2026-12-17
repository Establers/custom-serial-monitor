using SerialMonitor.Core.Automation;
using System.Text.Json;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;

namespace SerialMonitor.WinUI.Tests;

public sealed class AutomationSequenceMapperTests
{
    [Theory]
    [InlineData(null, null)]
    [InlineData(TxSendMode.Terminal, null)]
    [InlineData(null, TxLineEndingMode.None)]
    public void ResavingOneTabsEffectiveTxCannotFreezeAnotherTabsDefaults(TxSendMode? mode, TxLineEndingMode? ending)
    {
        var gui = new CommandSequence
        {
            Name = "Shared",
            Steps = [new() { CommandText = "41 42", TxMode = mode, LineEndingMode = ending }]
        };
        var a = AutomationSequenceMapper.Snapshot(gui, TxSendMode.Terminal, TxLineEndingMode.Crlf);
        var b = AutomationSequenceMapper.Snapshot(gui, TxSendMode.Hex, TxLineEndingMode.None);
        Assert.NotEqual(a.Steps[0], b.Steps[0]);
        var error = Assert.Throws<AutomationException>(() => AutomationSequenceMapper.EnsureCanOverwrite(gui, a));
        Assert.Equal("unsupported_sequence_feature", error.Code);
        Assert.Equal(b.Steps, AutomationSequenceMapper.Snapshot(gui, TxSendMode.Hex, TxLineEndingMode.None).Steps);
        AutomationSequenceMapper.EnsureCanOverwrite(AutomationSequenceMapper.Create(a), b);
    }

    [Fact]
    public void ExplicitRxCannotReplaceAnInheritedCheckButAnInheritingDefinitionCan()
    {
        var definition = new AutomationSequenceDefinition("Shared", 1, new[] { AutomationSequenceStep.RxCheck("Check", "41") });
        var gui = AutomationSequenceMapper.Create(definition);
        var resolved = AutomationSequenceMapper.Snapshot(gui, TxSendMode.Terminal, TxLineEndingMode.Crlf);
        var error = Assert.Throws<AutomationException>(() => AutomationSequenceMapper.EnsureCanOverwrite(gui, resolved));
        Assert.Equal("unsupported_sequence_feature", error.Code);
        AutomationSequenceMapper.EnsureCanOverwrite(gui, definition);
    }

    [Fact]
    public async Task RxPatternRoundTripsThroughGuiProfileOutsideCommandAndInheritsOnlyEnabledTx()
    {
        var input = JsonSerializer.Deserialize<JsonElement>("""
            {"name":"Observe","repeatCount":2,"steps":[
             {"command":"AA","txMode":"hex","captureMs":0},
             {"kind":"rxCheck","rxPattern":" Ready ","txMode":"text"},
             {"kind":"rxCheck","rxPattern":"AA ?? FF","delayAfterMs":500,"delayAfterMatchMs":0}]}
            """);
        var definition = AutomationSequenceValidation.Parse(input);
        var gui = AutomationSequenceMapper.Create(definition);
        AutomationSequenceMapper.EnsureCanOverwrite(gui, definition);
        Assert.Null(gui.Steps[2].TxMode);
        gui.Steps.Insert(1, new() { CommandText = "disabled", TxMode = TxSendMode.Terminal, IsEnabled = false });
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "profile.json");
            var service = new ProfileService();
            var profile = service.CreateDefaultProfile();
            profile.CommandSequences = [gui];
            await service.SaveAsync(path, profile, default);
            var copy = Assert.Single((await new ProfileService().LoadAsync(path, default)).CommandSequences);
            Assert.Equal("", copy.Steps[3].StoredCommandText);
            Assert.Equal("AA ?? FF", copy.Steps[3].RxPattern);
            var snapshot = AutomationSequenceMapper.Snapshot(copy, TxSendMode.Terminal, TxLineEndingMode.Crlf);
            Assert.Equal(" Ready ", snapshot.Steps[1].RxPattern);
            var rx = snapshot.Steps[2];
            Assert.Equal("hex", rx.TxMode);
            Assert.Null(rx.Command);
            Assert.Equal(500, rx.DelayAfterMs);
            Assert.Equal(0, rx.DelayAfterMatchMs);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void OverwriteProtectsChecksAndGuiOnlyFieldsOmittedFromSnapshots()
    {
        var definition = new AutomationSequenceDefinition("Observe", 1,
            [new(null, "x"), AutomationSequenceStep.RxCheck(null, "YES")]);
        var gui = AutomationSequenceMapper.Create(definition);
        var txOnly = definition with { Steps = [definition.Steps[0]] };
        Assert.Throws<AutomationException>(() => AutomationSequenceMapper.EnsureCanOverwrite(gui, txOnly));
        gui.Steps[1].IsEnabled = false;
        Assert.Throws<AutomationException>(() => AutomationSequenceMapper.EnsureCanOverwrite(gui, definition));
        gui.Steps[1].IsEnabled = true;
        gui.Steps[0].Comment = "Review before editing";
        Assert.Throws<AutomationException>(() => AutomationSequenceMapper.EnsureCanOverwrite(gui, definition));
        gui.Steps[0].Kind = (CommandSequenceStepKind)42;
        Assert.Throws<AutomationException>(() => AutomationSequenceMapper.Snapshot(gui, TxSendMode.Hex, TxLineEndingMode.Cr));
    }

    [Fact]
    public void RegisteredDefinitionKeepsExplicitBytesAndEvidenceSettingsAcrossGuiModes()
    {
        var original = new AutomationSequenceDefinition("Device check", 2,
        [
            new("Text", "  status\t", "text", "lf", 250, 30, new("text", "abcd")),
            new("Bytes", "00 ff", "hex", "none", 100, 0, new("hex", "00 FF"))
        ]);

        var gui = AutomationSequenceMapper.Create(original);
        var snapshot = AutomationSequenceMapper.Snapshot(gui, TxSendMode.Hex, TxLineEndingMode.Cr);

        Assert.Equal(original.Name, snapshot.Name);
        Assert.Equal(2, snapshot.RepeatCount);
        Assert.Equal(original.Steps, snapshot.Steps);
        Assert.Equal(new[] { 1, 2 }, gui.Steps.Select(step => step.StepNumber));
        Assert.Equal(TxSendMode.Terminal, gui.Steps[0].TxMode);
        Assert.Equal("  status\t", gui.Steps[0].CommandText);
    }

    [Fact]
    public void LegacyGuiDefaultsAreResolvedOnceAndSnapshotIsDetachedFromEdits()
    {
        var gui = new CommandSequence
        {
            Name = "Legacy",
            Steps = [new() { CommandText = "AA 55", DelayAfterMs = 50 }]
        };
        var snapshot = AutomationSequenceMapper.Snapshot(gui, TxSendMode.Hex, TxLineEndingMode.Crlf);

        gui.Name = "Edited";
        gui.Steps[0].CommandText = "BB";
        gui.Steps[0].LineEndingMode = TxLineEndingMode.None;
        gui.Steps.Clear();

        Assert.Equal("Legacy", snapshot.Name);
        var step = Assert.Single(snapshot.Steps);
        Assert.Equal("AA 55", step.Command);
        Assert.Equal("hex", step.TxMode);
        Assert.Equal("crlf", step.LineEnding);
        Assert.Equal(2000, step.CaptureMs);
        Assert.Null(step.Expect);
    }
}

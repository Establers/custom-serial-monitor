using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;
using SerialMonitor.WinUI.ViewModels;

namespace SerialMonitor.WinUI.Tests;

public sealed class SerialTabTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(115200)]
    [InlineData(1000000)]
    [InlineData(10000000)]
    public void DuplicateOffersTheConfiguredBaudRateExactlyOnce(int rate)
    {
        var profile = new ProfileService().CreateDefaultProfile();
        profile.SerialSettings.BaudRate = rate;
        var duplicate = SerialTabSettings.Capture(profile);
        duplicate.PrepareDuplicate();
        var choices = MainViewModel.CreateBaudRates(duplicate.Serial.BaudRate);
        Assert.Single(choices, value => value == rate);
        Assert.Contains(115200, choices);
        Assert.Equal(rate, duplicate.Expand(profile).SerialSettings.BaudRate);
        Assert.DoesNotContain(1000000, MainViewModel.CreateBaudRates());
    }

    [Theory]
    [InlineData("센서", "COM3", "센서_COM3")]
    [InlineData("센서", "COM4", "센서_COM4")]
    [InlineData(" ", " COM3 ", "COM3")]
    [InlineData("com3", "COM3", "COM3")]
    [InlineData("보드", null, "보드")]
    [InlineData(null, "", "")]
    public void AutomaticLogPrefixIdentifiesTheTabAndPort(string? alias, string? port, string expected)
    {
        Assert.Equal(expected, LogFileNamePolicy.TabPrefix(alias, port));
    }

    [Fact]
    public void NewAndDuplicatedTabsShareTheFolderAndStartWithAutomaticFileNames()
    {
        var service = new ProfileService();
        var profile = service.CreateDefaultProfile();
        profile.LogSettings.SaveDirectory = Path.Combine(Path.GetTempPath(), "SharedLogs");
        profile.CurrentSessionName = "original.log";
        var group = new SerialTabGroup(service, profile);
        var duplicate = SerialTabSettings.Capture(profile);
        duplicate.PrepareDuplicate();

        foreach (var tab in new[] { group.NewTab(), duplicate })
        {
            var expanded = tab.Expand(profile);
            Assert.Equal(profile.LogSettings.SaveDirectory, expanded.LogSettings.SaveDirectory);
            Assert.Empty(expanded.CurrentSessionName);
        }
        Assert.Equal("original.log", profile.CurrentSessionName);
    }

    [Fact]
    public async Task ProfileRoundTripKeepsDuplicateNamesIndependentAndRestoresNoLiveJobs()
    {
        var path = Path.Combine(Path.GetTempPath(), "SerialMonitor.WinUI.Tests", Guid.NewGuid().ToString("N"), "tabs.json");
        var service = new ProfileService();
        var profile = service.CreateDefaultProfile();
        var saved = new TxCommand("Sample", "first");
        var another = new TxCommand("Sample", "second");
        profile.SavedCommands = [saved, another];
        profile.CommandSequences = [new() { Name = "Boot", Steps = [new() { CommandText = "reset" }] }];
        var first = SerialTabSettings.Capture(profile);
        var second = SerialTabSettings.Capture(profile);
        first.Serial.PortName = "COM3";
        second.Serial.PortName = "COM12";
        first.Alias = second.Alias = "Device";
        first.ProtocolRole = 2;
        first.Monitor.UnitId = 25;
        first.Bridge.Enabled = true;
        first.Log.FileLoggingEnabled = true;
        first.DisabledRules.Add(profile.LogRules.First().TabRuleId);
        var firstRule = profile.LogRules.First();
        var local = new TabRuleOptions(true, false, true, true, true, false, true);
        first.RuleOptions[firstRule.TabRuleId] = local;
        first.History.CommandHistory.Add(new CommandHistoryEntry { CommandText = "hello" });
        first.History.SearchHistory.Add("fault");
        second.History.LastSearchText = "ready";
        second.Display.SelectedBackgroundPreset = 3;
        profile.SelectedSerialTabId = first.Id;
        profile.SerialTabs = [second, first];
        profile.TabLayout = new()
        {
            Stacked = true, Fraction = .4,
            First = new() { TabIds = [second.Id], SelectedId = second.Id },
            Second = new() { TabIds = [first.Id], SelectedId = first.Id }
        };
        profile.SharedModbusTemplate = new() { Groups = new() { Groups = [new() { Name = "test", Settings = first.Monitor.Clone() }] } };
        try
        {
            await service.SaveAsync(path, profile, CancellationToken.None);
            var loaded = await new ProfileService().LoadExistingAsync(path, CancellationToken.None);
            Assert.Equal(first.Id, loaded.SelectedSerialTabId);
            Assert.True(loaded.TabLayout!.Stacked);
            Assert.Equal(.4, loaded.TabLayout.Fraction);
            Assert.Equal(second.Id, Assert.Single(loaded.TabLayout.First!.TabIds!));
            Assert.Equal(first.Id, loaded.TabLayout.Second!.SelectedId);
            Assert.Equal(2, loaded.SerialTabs!.Count);
            Assert.Equal(second.Id, loaded.SerialTabs[0].Id);
            Assert.Equal(3, loaded.SerialTabs[0].Display.SelectedBackgroundPreset);
            Assert.Equal(first.Id, loaded.SerialTabs[1].Id);
            Assert.Equal(2, loaded.SerialTabs[1].ProtocolRole);
            Assert.All(loaded.SerialTabs, t => Assert.Equal("Device", t.Alias));
            var a = loaded.SerialTabs[1].Expand(loaded);
            var b = loaded.SerialTabs[0].Expand(loaded);
            Assert.Equal("COM3", a.SerialSettings.PortName);
            Assert.Equal("COM12", b.SerialSettings.PortName);
            Assert.False(a.BridgeSettings.Enabled);
            Assert.False(a.LogSettings.FileLoggingEnabled);
            Assert.Equal(25, a.ModbusSettings.UnitId);
            Assert.Equal(25, Assert.Single(loaded.SharedModbusTemplate!.Groups!.Groups).Settings.UnitId);
            Assert.NotEqual(a.ModbusSettings.UnitId, b.ModbusSettings.UnitId);
            Assert.False(a.LogRules.First().Enabled);
            Assert.True(b.LogRules.First().Enabled);
            Assert.Equal(local, TabRuleOptions.From(a.LogRules.First()));
            Assert.Equal(TabRuleOptions.From(firstRule), TabRuleOptions.From(b.LogRules.First()));
            Assert.Single(a.CommandSequences);
            Assert.Single(b.CommandSequences);
            Assert.Equal(2, a.SavedCommands.Count);
            Assert.Equal(2, b.SavedCommands.Count);
            Assert.Equal("hello", Assert.Single(a.PortHistories["COM3"].CommandHistory).CommandText);
            Assert.Equal("fault", Assert.Single(a.PortHistories["COM3"].SearchHistory));
            Assert.Equal("ready", b.PortHistories["COM12"].LastSearchText);
            Assert.Empty(b.PortHistories["COM12"].CommandHistory);
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    [Fact]
    public async Task TwoWindowsKeepNewHistoryAndDoNotRestoreAnotherWindowsExplicitClear()
    {
        var path = Path.Combine(Path.GetTempPath(), "SerialMonitor.WinUI.Tests", Guid.NewGuid().ToString("N"), "tabs.json");
        var seed = new ProfileService();
        var a = new ProfileService();
        var b = new ProfileService();
        try
        {
            var profile = await seed.LoadAsync(path, CancellationToken.None);
            var legacy = await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken);
            var tab = SerialTabSettings.Capture(profile);
            tab.History.SearchHistory.Add("before");
            profile.SerialTabs = [tab];
            await seed.SaveAsync(path, profile, CancellationToken.None);
            var backup = Assert.Single(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.before-tabs-*.json"));
            Assert.Equal(legacy, await File.ReadAllBytesAsync(backup, TestContext.Current.CancellationToken));
            var left = await a.LoadExistingAsync(path, CancellationToken.None);
            var right = await b.LoadExistingAsync(path, CancellationToken.None);
            left.SerialTabs![0].History.SearchHistory = ["first"];
            right.SerialTabs![0].History.SearchHistory.Add("second");
            await a.SaveAsync(path, left, CancellationToken.None);
            await b.SaveAsync(path, right, CancellationToken.None);
            await a.SaveAsync(path, left, CancellationToken.None);
            var merged = await seed.LoadExistingAsync(path, CancellationToken.None);
            Assert.Equal(new[] { "first", "second" }, merged.SerialTabs![0].History.SearchHistory);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
            foreach (var backup in Directory.GetFiles(Path.GetDirectoryName(path)!, "*.before-tabs-*.json"))
                File.Delete(backup);
        }
    }

    [Fact]
    public void DuplicateCopiesChoicesAndProtocolWithoutPortHistoryOrSharedMutableSettings()
    {
        var profile = new ProfileService().CreateDefaultProfile();
        profile.SerialSettings.BaudRate = 57600;
        profile.SerialSettings.PortName = "COM7";
        profile.BridgeSettings.VirtualPortName = "COM10";
        profile.UiSettings.LastSearchText = "abc";
        profile.ModbusPolling = new() { Groups = [new() { Name = "measurements" }] };
        var tab = SerialTabSettings.Capture(profile);
        var ruleId = profile.LogRules[0].TabRuleId;
        tab.DisabledRules.Add(profile.LogRules[0].TabRuleId);
        var copy = SerialTabSettings.Capture(tab.Expand(profile), tab);
        copy.PrepareDuplicate();
        Assert.NotEqual(tab.Id, copy.Id);
        Assert.Empty(copy.Serial.PortName);
        Assert.Null(copy.LastConnection);
        Assert.Empty(copy.Bridge.VirtualPortName);
        Assert.Equal(57600, copy.Serial.BaudRate);
        Assert.Equal("", copy.History.LastSearchText);
        Assert.Equal(tab.RuleOptions[ruleId], copy.RuleOptions[ruleId]);
        Assert.Contains(profile.LogRules[0].TabRuleId, copy.DisabledRules);
        copy.Polling!.Groups[0].Settings.UnitId = 99;
        Assert.NotEqual(99, tab.Polling!.Groups[0].Settings.UnitId);
        copy.RuleOptions.Clear();
        Assert.Contains(ruleId, tab.RuleOptions.Keys);
        Assert.Equal("COM7", tab.Serial.PortName);
    }

    [Fact]
    public void OldHiddenListsNoLongerFilterCommandsOrSequences()
    {
        var profile = new ProfileService().CreateDefaultProfile();
        profile.SavedCommands = [new TxCommand("Test", "ping")];
        profile.CommandSequences = [new() { Name = "Boot" }];
        var rule = profile.LogRules[0];
        // In this format the shared value could come from a different tab.
        profile.LogRules[1].Enabled = false;
        var json = $$"""
            { "DisabledRules": ["{{rule.TabRuleId}}"], "HiddenSequences": ["Boot"],
              "HiddenCommands": ["{{profile.SavedCommands[0].LibraryId}}"] }
            """;
        var tab = System.Text.Json.JsonSerializer.Deserialize<SerialTabSettings>(json)!;
        var restored = tab.Expand(profile);
        Assert.False(restored.LogRules[0].Enabled);
        Assert.True(restored.LogRules[1].Enabled);
        Assert.Equal(TabRuleOptions.From(rule), TabRuleOptions.From(restored.LogRules[0]));
        Assert.Equal("Boot", Assert.Single(restored.CommandSequences).Name);
        Assert.Equal("ping", Assert.Single(restored.SavedCommands).CommandText);
    }

    [Fact]
    public void ReopeningUsesDefaultsOnlyForRulesWithoutLocalChoices()
    {
        var profile = new ProfileService().CreateDefaultProfile();
        var existing = profile.LogRules[0];
        existing.Enabled = false;
        var tab = SerialTabSettings.Capture(profile);
        tab.DisabledRules.Remove(existing.TabRuleId); // explicitly enabled here
        var trigger = new LogRule { Name = "Boot", Keyword = "ready", TriggerSequenceName = "Init" };
        var imported = Assert.Single(LogRuleTransfer.PrepareImport(profile.LogRules, new[] { trigger }).Added);
        profile.LogRules.Add(imported);
        profile.LogRules.Add(new LogRule { Name = "Status", Keyword = "status" });

        var restored = tab.Expand(profile).LogRules;
        Assert.True(restored[0].Enabled);
        Assert.False(restored[^2].Enabled);
        Assert.True(restored[^1].Enabled);
        Assert.False(existing.Enabled);
        var empty = System.Text.Json.JsonSerializer.Deserialize<SerialTabSettings>(
            """{"DisabledRules":[],"RuleOptions":{}}""")!;
        Assert.False(empty.Expand(profile).LogRules[^2].Enabled);
    }

    [Fact]
    public void PortableRuleIsIndependentOfLocalTabIds()
    {
        var local = new LogRule { Name = "Fault", Keyword = "FAULT" };
        var token = TestContext.Current.CancellationToken;
        var restored = LogRuleTransfer.Decode(LogRuleTransfer.Encode(new[] { local }, token), token);
        Assert.NotEqual(local.TabRuleId, restored[0].TabRuleId);
        var duplicate = LogRuleTransfer.PrepareImport(new[] { local }, restored);
        Assert.Empty(duplicate.Added);
        Assert.Equal(1, duplicate.Duplicates);
    }

    [Fact]
    public void TabLogBudgetsCanBeSmallerThanSettingsMinimumAndAreBounded()
    {
        var buffer = new LogViewModel(10000);
        buffer.SetRetainedByteLimit(128 * 1024);
        buffer.AddRange(Enumerable.Range(0, 4000).Select(i => LogLine.Rx($"message {i:D4}")).ToArray());
        Assert.InRange(buffer.RetainedMemoryBytes, 1, 128 * 1024);
        Assert.Throws<ArgumentOutOfRangeException>(() => buffer.SetRetainedByteLimit(0));
    }
}

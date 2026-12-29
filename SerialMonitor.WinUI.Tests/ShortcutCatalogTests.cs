using System.Text.Json.Nodes;
using System.Text.Json;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.ViewModels;
using Windows.System;

namespace SerialMonitor.WinUI.Tests;

public sealed class ShortcutCatalogTests
{
    [Theory]
    [InlineData(0, 11, true, 10)]
    [InlineData(10, 11, false, 0)]
    [InlineData(10, 12, false, 11)]
    [InlineData(1, 12, true, 0)]
    [InlineData(-1, 12, true, 11)]
    [InlineData(-1, 12, false, 0)]
    [InlineData(0, 0, true, -1)]
    public void TabNavigationUsesTheActualTabCount(int current, int count, bool previous, int expected)
    {
        var action = previous ? AppShortcutAction.PreviousTab : AppShortcutAction.NextTab;
        var modifiers = VirtualKeyModifiers.Control | (previous ? VirtualKeyModifiers.Shift : VirtualKeyModifiers.None);
        Assert.True(AppShortcuts.Catalog.Matches(action, VirtualKey.Tab, modifiers));
        Assert.False(AppShortcuts.Catalog.Matches(action, VirtualKey.Tab, modifiers ^ VirtualKeyModifiers.Shift));
        Assert.False(AppShortcuts.Catalog.Matches(action, VirtualKey.Tab, VirtualKeyModifiers.None));
        Assert.Equal(expected, InspectorTabNavigation.Move(current, count, previous));
    }

    [Fact]
    public void EveryBindingAvailableInSerialTabsIsReserved()
    {
        var catalog = AppShortcuts.Catalog;
        Assert.Equal(Enum.GetValues<AppShortcutAction>().Length, catalog.Bindings.Select(binding => binding.Action).Distinct().Count());
        foreach (var binding in catalog.Bindings)
        {
            var text = SavedCommandShortcut.CreateGestureText(binding.Key, binding.Modifiers)!;
            Assert.True(catalog.Matches(binding.Action, binding.Key, binding.Modifiers), text);
            if (catalog.SftpOnly(binding.Action)) continue;
            Assert.NotNull(ShortcutReservations.Find(text));
            Assert.Null(SavedCommandShortcut.CreateText(binding.Key, binding.Modifiers));
            Assert.False(MainViewModel.TryNormalizeSavedCommandShortcut(text, out _, out _), text);
        }
        // CI compares the compiled .NET catalog with the actual browser asset.
        var auditPath = Environment.GetEnvironmentVariable("SERIAL_MONITOR_SHORTCUT_AUDIT");
        if (!string.IsNullOrWhiteSpace(auditPath))
        {
            auditPath = Path.GetFullPath(auditPath);
            Directory.CreateDirectory(Path.GetDirectoryName(auditPath)!);
            File.WriteAllText(auditPath, JsonSerializer.Serialize(catalog.Bindings.Select(binding => new
            {
                action = binding.Action.ToString(), sftpOnly = catalog.SftpOnly(binding.Action),
                gesture = SavedCommandShortcut.CreateGestureText(binding.Key, binding.Modifiers)
            })));
        }
    }

    [Fact]
    public void EntireRecordableKeySpaceCannotOverlapAnyBuiltInAction()
    {
        foreach (var key in Enum.GetValues<VirtualKey>())
        for (var bits = 0; bits < 16; bits++)
        {
            var modifiers = (VirtualKeyModifiers)bits;
            var recorded = SavedCommandShortcut.CreateText(key, modifiers);
            if (recorded is null) continue;
            Assert.True(MainViewModel.TryNormalizeSavedCommandShortcut(recorded, out _, out _), recorded);
            Assert.Null(AppShortcuts.Catalog.Find(recorded));
            foreach (var action in Enum.GetValues<AppShortcutAction>().Where(a => !AppShortcuts.Catalog.SftpOnly(a)))
                Assert.False(AppShortcuts.Catalog.Matches(action, key, modifiers), $"{action}: {recorded}");
        }
    }

    [Fact]
    public void AddingGestureToActionAutomaticallyAddsMatchingAndReservation()
    {
        var asset = AppShortcuts.ReadAsset();
        var definitions = JsonNode.Parse(asset.Trim()[ShortcutCatalog.AssetPrefix.Length..^1])!.AsArray();
        definitions.Single(node => node!["action"]!.GetValue<string>() == nameof(AppShortcutAction.GoTo))!["gestures"]!.AsArray().Add("F2");
        var future = ShortcutCatalog.ParseAsset(ShortcutCatalog.AssetPrefix + definitions.ToJsonString() + ";");

        Assert.Null(AppShortcuts.Catalog.Find("F2"));
        Assert.True(AppShortcuts.Catalog.Matches(AppShortcutAction.SftpRename, VirtualKey.F2, VirtualKeyModifiers.None));
        Assert.Equal("F2", SavedCommandShortcut.CreateText(VirtualKey.F2, VirtualKeyModifiers.None));
        Assert.False(AppShortcuts.Catalog.Matches(AppShortcutAction.GoTo, VirtualKey.F2, VirtualKeyModifiers.None));
        Assert.True(future.Matches(AppShortcutAction.GoTo, VirtualKey.F2, VirtualKeyModifiers.None));
        Assert.NotNull(future.Find("F2"));
        Assert.Contains("F2", future.ReservedKeys);
    }

    [Theory]
    [InlineData(VirtualKey.C, VirtualKeyModifiers.Menu | VirtualKeyModifiers.Shift, nameof(AppShortcutAction.SearchCase))]
    [InlineData(VirtualKey.W, VirtualKeyModifiers.Menu | VirtualKeyModifiers.Shift, nameof(AppShortcutAction.SearchWord))]
    [InlineData(VirtualKey.R, VirtualKeyModifiers.Menu | VirtualKeyModifiers.Shift, nameof(AppShortcutAction.SearchRegex))]
    [InlineData(VirtualKey.F4, VirtualKeyModifiers.Shift, nameof(AppShortcutAction.SearchPrevious))]
    [InlineData(VirtualKey.Enter, VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift, nameof(AppShortcutAction.EditorConfirm))]
    public void PreviouslyImplicitModifierVariantsAreAlsoCovered(VirtualKey key, VirtualKeyModifiers modifiers, string action)
    {
        Assert.True(AppShortcuts.Catalog.Matches(Enum.Parse<AppShortcutAction>(action), key, modifiers));
        Assert.NotNull(ShortcutReservations.Find(SavedCommandShortcut.CreateGestureText(key, modifiers)));
    }
}

using System.Text.Json;
using SerialMonitor.Core.Modbus;
using SerialMonitor.Core.Protocols;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.ViewModels;

namespace SerialMonitor.WinUI.Tests;

public sealed class ModbusProductGroupsTests
{
    private static ModbusSensorPoint Point(int address, int area = 3) =>
        new() { Area = area, Address = address, Name = $"P{address}", InitialValue = "0" };

    [Fact]
    public void ContiguousGroupsSplitBeforeWidePointsAndPreserveBitFieldsInTheProfile()
    {
        var wide = Point(124);
        wide.ValueType = ModbusValueType.UInt32;
        wide.Unit = "V";
        wide.Scale = 0.5;
        wide.SwapBytes = wide.SwapWords = wide.Writable = true;
        wide.BitFields = [new() { Name = "모드", Offset = 16, Width = 3 }];
        var definition = new ModbusSensorDefinition
        {
            SchemaVersion = 1, Name = new string('가', 128), UnitId = 1,
            Points = [wide, Point(0, 1), Point(1, 1), Point(0, 2), Point(128), Point(65535, 4),
                .. Enumerable.Range(0, 124).Select(i => Point(i))]
        };
        definition.Validate();
        var groups = ModbusProductGroups.Create(definition, 247);
        Assert.Equal(new[] { (1, 0, 2), (2, 0, 1), (3, 0, 124), (3, 124, 2), (3, 128, 1), (4, 65535, 1) },
            groups.Select(g => ((int)g.Settings.Function, g.Settings.Address, g.Settings.Quantity)));
        Assert.All(groups, group =>
        {
            group.Validate();
            Assert.Equal(247, group.Settings.UnitId);
            Assert.False(group.Enabled);
        });
        Assert.True(wide.Writable);
        var original = new ModbusPollingSettings { Groups = [new() { Name = "keep" }] };
        var editor = new ModbusPollingEditorViewModel(original);
        Assert.True(editor.AddProductGroups(groups, false), editor.Error);
        Assert.Single(original.Groups);
        Assert.True(editor.TryApply(out var result), editor.Error);
        Assert.Equal(groups[0].Id, result.SelectedGroupId);
        Assert.True(result.Groups[0].Enabled);
        Assert.False(result.Groups[1].Enabled);
        var restored = JsonSerializer.Deserialize<ModbusPollingSettings>(JsonSerializer.Serialize(result))!;
        restored.Validate();
        var range = restored.Groups[4].Settings;
        var item = Assert.Single(range.Items);
        Assert.Throws<InvalidOperationException>(() => range.ValidateWrite(124, 2));
        var row = new ModbusRegisterRow(124, 0, 2, 2, item);
        row.Update([0x0200, 0x0300], range, true, DateTimeOffset.Now);
        Assert.Equal("P124", row.NameText);
        Assert.Equal("98305", row.EngineeringValueText);
        Assert.Equal("98305 V · b16–18 모드=3", row.ValueText);
    }

    [Fact]
    public void InvalidIdDraftOrGroupBudgetCannotPartiallyAddRanges()
    {
        var product = new ModbusSensorDefinition { Name = "test", Points = [Point(0), Point(2)] };
        Assert.Throws<ArgumentException>(() => ModbusProductGroups.Create(product, 0));
        var groups = ModbusProductGroups.Create(product, 2);
        var editor = new ModbusPollingEditorViewModel(new()) { UnitText = "-1" };
        Assert.False(editor.AddProductGroups(groups, true));
        Assert.Empty(editor.Groups);
        Assert.Equal("-1", editor.UnitText);
        editor.UnitText = "1";
        Assert.True(editor.AddProductGroups(groups, true), editor.Error);
        Assert.True(editor.Groups[^1].Group!.Enabled);
        Assert.False(groups[0].Enabled);

        product.Points = Enumerable.Range(0, 33).Select(i => Point(i * 2)).ToList();
        Assert.Throws<ArgumentException>(() => ModbusProductGroups.Create(product, 2));
        product.Points.RemoveAt(32);
        var full = ModbusProductGroups.Create(product, 2);
        Assert.False(editor.AddProductGroups(full, false));
        Assert.Equal(3, editor.Groups.Count);
    }
}

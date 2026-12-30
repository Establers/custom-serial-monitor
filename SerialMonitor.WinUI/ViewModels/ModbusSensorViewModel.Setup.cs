using System.Globalization;
using System.Text.Json;
using SerialMonitor.Core.Modbus;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;

namespace SerialMonitor.WinUI.ViewModels;

internal readonly record struct SimulatorRevision(string? ProductId, string Json, int Mode, string Delay, ModbusSensorSession? Session);

public sealed partial class ModbusSensorViewModel
{
    internal SimulatorRevision SetupRevision => new(ProfileProductId, Json, TestModeIndex, TestDelayText, LiveSession);

    internal ModbusSimulatorSetup CaptureSimulator()
    {
        if (IsDelayTest && Delay == 0)
            throw new InvalidOperationException(UiText.Format("ModbusSetupBadDelay",
                "In Simulator → Response test, enter an extra delay of 1–{0} ms.", ModbusResponseTest.MaximumDelayMs));
        return new(TestMode, IsDelayTest ? Delay : 0);
    }

    // Run off the UI thread against the stopped session's immutable register map.
    // A master could leave a partial float or NaN. Never silently round a snapshot.
    internal static ModbusSetupProduct? CopyWithLastValues(ModbusSetupProduct original, ModbusSensorSnapshot snapshot)
    {
        var copy = ModbusSensorDefinition.Parse(ModbusDeviceLibrary.Serialize(original.Product));
        if (snapshot.Points.Length != copy.Points.Count) return null;
        var changed = false;
        foreach (var state in snapshot.Points)
        {
            if (state.Revision == 0) continue;
            var point = copy.Points[state.Index];
            var item = point.Item();
            var words = state.Words.AsSpan();
            if (words.SequenceEqual(ModbusItemCodec.Encode(point.InitialValue, item, point.Area <= 2))) continue;
            try { point.InitialValue = ModbusPortableValues.ExactInput(words, item, point.Area <= 2); }
            catch (ArgumentException) { return null; }
            changed = true;
        }
        if (!changed) return null;
        try
        {
            var json = ModbusDeviceLibrary.Serialize(copy);
            return new([], JsonSerializer.Deserialize<JsonElement>(json)) { Simulator = original.Simulator };
        }
        catch (IOException) { return null; } // The optional copy may exceed the library's UTF-8 limit.
    }

    internal void ApplySimulator(ModbusDevicePreset product, ModbusSimulatorSetup settings)
    {
        // Use the receiving library's identity, even if its copy was renamed.
        var existing = Products.FirstOrDefault(p => p.Id == product.Id);
        if (existing is null) Products.Add(product);
        else if (existing.Json != product.Json) Products[Products.IndexOf(existing)] = product;
        else product = existing;

        if (ReferenceEquals(SelectedProduct, product)) Validate();
        else SelectedProduct = product;
        TestModeIndex = (int)settings.TestMode;
        if (IsDelayTest) TestDelayText = settings.ExtraDelayMs.ToString(CultureInfo.InvariantCulture);
        ShowFeedback(UiText.Format("ModbusSetupSimulatorReady",
            "ID {0} ready. Check the initial values before starting responses.", product.Definition.UnitId));
    }
}

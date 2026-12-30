using System.Globalization;
using System.Text.Json;
using SerialMonitor.Core.Modbus;
using SerialMonitor.WinUI.Models;

namespace SerialMonitor.WinUI.Services;

// Display numbers are entered in the user's culture. A portable file must
// reproduce the same register words when opened on a different PC.
internal static class ModbusPortableValues
{
    public static ModbusSetup ForExport(ModbusSetup setup)
    {
        var commands = setup.Commands?.Clone();
        foreach (var command in commands?.Commands ?? [])
            foreach (var step in command.Steps)
                step.Value = PortableInput(step.Value, step.Item, step.Function == 1);

        var products = setup.Products?.Select(product =>
        {
            var copy = ModbusSensorDefinition.Parse(ModbusDeviceLibrary.Serialize(product.Product));
            Normalize(copy);
            return new ModbusSetupProduct(product.UnitIds,
                JsonSerializer.Deserialize<JsonElement>(ModbusDeviceLibrary.Serialize(copy))) { Simulator = product.Simulator };
        }).ToArray();
        return setup with { Commands = commands, Products = products };
    }

    public static void Normalize(ModbusSensorDefinition copy)
    {
        foreach (var point in copy.Points)
            point.InitialValue = PortableInput(point.InitialValue, point.Item(), point.Area <= 2);
    }

    // Older files have no source locale. A numeric-looking label with a
    // localized separator could mean either a raw key or an engineering value.
    public static void RejectAmbiguousLabels(ModbusCommandSettings? settings)
    {
        foreach (var command in settings?.Commands ?? [])
            foreach (var step in command.Steps)
                if (IsAmbiguousLabel(step.Value.Trim(), step.Item))
                    throw new JsonException("Ambiguous numeric command label.");
    }

    private static bool IsAmbiguousLabel(string text, ModbusItemDefinition item) =>
        item.ValueNames.Any(n => string.Equals(n.Name.Trim(), text, StringComparison.OrdinalIgnoreCase)) &&
        !double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out _) &&
        (double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out _) ||
         double.TryParse(text.Replace(',', '.').Replace('٫', '.').Replace('−', '-'),
            NumberStyles.Float, CultureInfo.InvariantCulture, out _));

    private static string PortableInput(string value, ModbusItemDefinition item, bool coil)
    {
        var text = value.Trim();
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ||
            double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out _)) return value;
        if (!IsAmbiguousLabel(text, item) &&
            !double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out _)) return value;
        return ExactInput(ModbusItemCodec.Encode(value, item, coil), item, coil);
    }

    internal static string ExactInput(ReadOnlySpan<ushort> words, ModbusItemDefinition item, bool coil)
    {
        var format = CultureInfo.CurrentCulture.NumberFormat;
        var value = ModbusItemCodec.FormatEngineeringValue(words, item)
            .Replace(format.NumberDecimalSeparator, ".", StringComparison.Ordinal);
        if (format.NegativeSign.Length > 0 && format.NegativeSign != "-")
            value = value.Replace(format.NegativeSign, "-", StringComparison.Ordinal);
        if (format.PositiveSign.Length > 0 && format.PositiveSign != "+")
            value = value.Replace(format.PositiveSign, "+", StringComparison.Ordinal);
        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out _) ||
            !words.SequenceEqual(ModbusItemCodec.Encode(value, item, coil)))
            throw new ArgumentException("Cannot represent the register value exactly.");
        return value;
    }
}

using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Unicode;
using SerialMonitor.Core.Modbus;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;

namespace SerialMonitor.WinUI.Services;

internal static class ModbusSetupTransfer
{
    private const int MaximumBytes = 8 * 1024 * 1024;
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
        IgnoreReadOnlyProperties = true,
        RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false,
        Converters = { new JsonStringEnumConverter() }
    };

    public static Task<ModbusSetup> ReadAsync(string path, CancellationToken token) => Task.Run(async () =>
    {
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
        CheckLength(input.Length);
        var bytes = new byte[(int)input.Length];
        await input.ReadExactlyAsync(bytes, token);
        try
        {
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { AllowDuplicateProperties = false });
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                (document.RootElement.TryGetProperty("Products", out var products) &&
                 (products.ValueKind != JsonValueKind.Array || products.GetArrayLength() > 248)))
                throw new JsonException();
            var setup = document.RootElement.Deserialize<ModbusSetup>(Options) ?? throw new JsonException();
            setup.Validate();
            ModbusPortableValues.RejectAmbiguousLabels(setup.Commands);
            // Profile converters tolerate missing fields for older versions. A shared
            // file must not silently default a lost item, access flag or write check.
            if (!JsonElement.DeepEquals(document.RootElement, JsonSerializer.SerializeToElement(setup, Options)))
                throw new JsonException();
            return setup;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException or OverflowException)
        {
            throw new InvalidDataException(UiText.Get("ModbusSetupInvalid",
                "Choose a complete JSON file exported from Device test → Read settings. Product JSON opens in Device definitions."), ex);
        }
    }, token);

    public static Task WriteAsync(string path, ModbusSetup setup, CancellationToken token) => Task.Run(async () =>
    {
        setup.Validate();
        var portable = ModbusPortableValues.ForExport(setup);
        await WriteFileAsync(path, output => JsonSerializer.SerializeAsync(output, portable, Options, token), token);
    }, token);

    public static Task ExportDeviceAsync(string path, ModbusDevicePreset product, int unitId, CancellationToken token) => Task.Run(async () =>
    {
        // The catalog entry can be shared by multiple IDs and the simulator.
        var copy = ModbusSensorDefinition.Parse(product.Json);
        copy.UnitId = unitId;
        ModbusPortableValues.Normalize(copy);
        copy.Validate();
        var bytes = System.Text.Encoding.UTF8.GetBytes(ModbusDeviceLibrary.Serialize(copy));
        await WriteFileAsync(path, output => output.WriteAsync(bytes, token).AsTask(), token);
    }, token);

    private static async Task WriteFileAsync(string path, Func<Stream, Task> write, CancellationToken token)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                4096, FileOptions.Asynchronous))
            {
                await write(output);
                CheckLength(output.Position);
            }
            token.ThrowIfCancellationRequested();
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static void CheckLength(long length)
    {
        if (length > MaximumBytes)
            throw new InvalidDataException(UiText.Get("ModbusSetupSize", "Device test files are limited to 8 MiB."));
    }
}

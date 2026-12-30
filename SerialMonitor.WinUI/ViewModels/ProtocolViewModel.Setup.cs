using System.Text.Json;
using SerialMonitor.Core.Modbus;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;

namespace SerialMonitor.WinUI.ViewModels;

public sealed partial class ProtocolViewModel
{
    internal long LinkRevision { get; private set; }

    internal async Task<ModbusSetupProduct[]> CaptureSetupProductsAsync(CancellationToken token)
    {
        if (_monitorProducts.Count == 0) return [];
        var links = _monitorProducts.OrderBy(p => p.Key).GroupBy(p => p.Value).ToArray();
        var catalog = (await _deviceLibrary.LoadAsync(token)).Items.ToDictionary(p => p.Id);
        return await Task.Run(() => links.Select(group =>
        {
            token.ThrowIfCancellationRequested();
            if (!catalog.TryGetValue(group.Key, out var preset))
                throw new InvalidDataException(UiText.Format("ModbusSetupMissingDevice",
                    "Product missing for ID {0}. Relink it or unlink it in Device definitions.", group.First().Key));
            return new ModbusSetupProduct(group.Select(p => p.Key).ToArray(),
                JsonSerializer.SerializeToElement(preset.Definition, ModbusDeviceLibrary.JsonOptions));
        }).ToArray(), token);
    }

    // Import into the local library first. Never use a sender's local file IDs,
    // overwrite a product shared by other tabs or publish a partially linked set.
    internal async Task ImportSetupProductsAsync(ModbusSetupProduct[] products, Action applyTab, CancellationToken token)
    {
        if (_catalogLoad is { IsCompleted: false } loading) await loading;
        var catalog = (await _deviceLibrary.LoadAsync(token)).Items.ToDictionary(p => p.Id);
        var created = new List<ModbusDevicePreset>();
        var links = new Dictionary<int, string>();
        try
        {
            foreach (var product in products)
            {
                token.ThrowIfCancellationRequested();
                var match = await Task.Run(() => FindOrNameProduct(product, catalog.Values), token);
                var local = match.Existing;
                if (local is null)
                {
                    local = await _deviceLibrary.SaveAsync(match.Json, null, token);
                    created.Add(local);
                    catalog.Add(local.Id, local);
                }
                foreach (var id in product.UnitIds) links.Add(id, local.Id);
            }
            token.ThrowIfCancellationRequested();
            applyTab();
        }
        catch
        {
            foreach (var item in created)
            {
                try { await _deviceLibrary.DeleteAsync(item, CancellationToken.None); }
                catch (Exception ex) { RuntimeDiagnostics.RecordError("Modbus.SetupRollback", ex); }
            }
            throw;
        }

        _deviceCatalog = catalog;
        _catalogLoaded = true;
        foreach (var (id, key) in links) _monitorProducts[id] = key;
        LinkRevision++;
        MonitorProductsChanged();
        // Do not reset the simulator's selection or last values when adding products.
        if (Sensor is { CanManage: true } sensor)
            foreach (var item in created)
                if (sensor.Products.All(p => p.Id != item.Id)) sensor.Products.Add(item);
    }

    private static (ModbusDevicePreset? Existing, string Json) FindOrNameProduct(
        ModbusSetupProduct source, IEnumerable<ModbusDevicePreset> local)
    {
        var copy = ModbusSensorDefinition.Parse(ModbusDeviceLibrary.Serialize(source.Product));
        var original = copy.Name;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var preset in local)
        {
            var name = preset.Definition.Name;
            names.Add(name);
            // Reuse an earlier numbered copy on repeated imports.
            if (name != original && !name.StartsWith(original[..Math.Min(original.Length, 110)] + " (", StringComparison.Ordinal))
                continue;
            copy.Name = name;
            if (ModbusDeviceLibrary.Serialize(copy) == ModbusDeviceLibrary.Serialize(preset.Definition))
                return (preset, "");
        }
        copy.Name = ModbusDeviceLibrary.UniqueName(original, names);
        return (null, ModbusDeviceLibrary.Serialize(copy));
    }
}

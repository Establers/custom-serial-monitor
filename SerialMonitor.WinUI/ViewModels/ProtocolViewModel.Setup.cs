using System.Text.Json;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;

namespace SerialMonitor.WinUI.ViewModels;

public sealed partial class ProtocolViewModel
{
    internal long LinkRevision { get; private set; }

    internal async Task<ModbusSetupProduct[]> CaptureSetupProductsAsync(CancellationToken token,
        List<ModbusSetupOmission>? omissions = null)
    {
        var simulatorId = Sensor?.ProfileProductId;
        if (_monitorProducts.Count == 0 && simulatorId is null) return [];
        ModbusSimulatorSetup? simulator = null;
        if (simulatorId is not null)
        {
            try { simulator = Sensor!.CaptureSimulator(); }
            catch (InvalidOperationException ex) when (omissions is not null)
            {
                omissions.Add(new("Simulator", ex.Message));
                simulatorId = null;
            }
        }
        var active = Sensor?.SelectedProduct;
        var stopped = Sensor?.LiveSession is { IsRunning: false, Snapshot.Revision: > 0 } session ? session.Snapshot : null;
        var links = _monitorProducts.OrderBy(p => p.Key).GroupBy(p => p.Value)
            .ToDictionary(g => g.Key, g => g.Select(p => p.Key).ToArray());

        // Each role may still be using a different revision of the same local
        // product. Never replace an active definition with a newer disk copy.
        var observed = _deviceCatalog;
        var loadMonitor = !_catalogLoaded && links.Count > 0;
        if (loadMonitor || (simulatorId is not null && active is null))
        {
            var disk = (await _deviceLibrary.LoadAsync(token)).Items.ToDictionary(p => p.Id);
            if (loadMonitor) observed = disk;
            if (simulatorId is not null) active ??= disk.GetValueOrDefault(simulatorId);
        }
        return await Task.Run(() =>
        {
            var result = new List<ModbusSetupProduct>();
            foreach (var (key, ids) in links)
            {
                token.ThrowIfCancellationRequested();
                if (observed.TryGetValue(key, out var preset))
                {
                    result.Add(new(ids, JsonSerializer.SerializeToElement(preset.Definition, ModbusDeviceLibrary.JsonOptions)));
                    continue;
                }
                var warning = UiText.Format("ModbusSetupMissingDevice",
                    "Product missing for ID {0}. Relink it or unlink it in Device definitions.", string.Join(", ", ids));
                if (omissions is null) throw new InvalidDataException(warning);
                omissions.Add(new("Products", warning));
            }
            if (simulator is not null)
            {
                if (active is null || active.Id != simulatorId)
                {
                    var warning = UiText.Get("ModbusSetupMissingSimulator", "Select a product in the simulator before exporting.");
                    if (omissions is null) throw new InvalidDataException(warning);
                    omissions.Add(new("Simulator", warning));
                }
                else
                {
                    var definition = JsonSerializer.SerializeToElement(active.Definition, ModbusDeviceLibrary.JsonOptions);
                    var i = result.FindIndex(p => JsonElement.DeepEquals(p.Definition, definition));
                    var product = i < 0 ? new ModbusSetupProduct([], definition) : result[i];
                    product = product with { Simulator = simulator };
                    if (stopped is not null)
                        product = product with { WithLastValues = ModbusSensorViewModel.CopyWithLastValues(product, stopped) };
                    if (i < 0) result.Add(product);
                    else result[i] = product;
                }
            }
            return result.ToArray();
        }, token);
    }

    internal async Task ImportSetupProductsAsync(ModbusSetupProduct[] products, Action applyTab, CancellationToken token)
    {
        if (_catalogLoad is { IsCompleted: false } loading) await loading;
        var simulatorIndex = Array.FindIndex(products, p => p.Simulator is not null);
        if (simulatorIndex >= 0 && Sensor is not { CanManage: true })
            throw new InvalidOperationException(UiText.Get("ModbusSetupStopSensor", "Stop the simulator before importing."));
        if (!_catalogLoaded && _monitorProducts.Count > 0) await LoadMonitorCatalogAsync();

        await _deviceLibrary.ImportAsync(products.Select(p => p.Product).ToArray(), resolved =>
        {
            var links = new Dictionary<int, string>();
            var catalog = new Dictionary<string, ModbusDevicePreset>(_deviceCatalog);
            for (var i = 0; i < products.Length; i++)
            {
                if (products[i].UnitIds.Length == 0) continue;
                var local = resolved[i];
                catalog[local.Id] = local;
                foreach (var id in products[i].UnitIds) links.Add(id, local.Id);
            }
            // An ID that was not checked must keep its original decoding even if
            // the product on disk changed while the selection dialog was open.
            foreach (var (id, key) in _monitorProducts)
                if (!links.ContainsKey(id) && _deviceCatalog.GetValueOrDefault(key)?.Json != catalog.GetValueOrDefault(key)?.Json)
                    throw new InvalidOperationException(UiText.Get("ModbusSetupChanged", "The tab changed. Reopen the file."));

            token.ThrowIfCancellationRequested();
            applyTab();
            if (links.Count > 0)
            {
                _deviceCatalog = catalog;
                _catalogLoaded = true;
                foreach (var (id, key) in links) _monitorProducts[id] = key;
                LinkRevision++;
            }
            return () =>
            {
                if (Sensor is { CanManage: true } sensor)
                {
                    if (simulatorIndex >= 0)
                        sensor.ApplySimulator(resolved[simulatorIndex], products[simulatorIndex].Simulator!);
                    foreach (var item in resolved)
                        if (sensor.Products.All(p => p.Id != item.Id)) sensor.Products.Add(item);
                }
                if (links.Count > 0) MonitorProductsChanged();
            };
        }, token);
    }
}

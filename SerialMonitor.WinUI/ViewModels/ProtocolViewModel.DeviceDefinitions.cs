using Microsoft.UI.Xaml;
using SerialMonitor.Core.Protocols;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Services;

namespace SerialMonitor.WinUI.ViewModels;

public sealed record ModbusMonitorProductRow(int UnitId, string Name)
{
    public string Label => UiText.Format("ModbusObservedAssignment", "ID {0} · {1}", UnitId, Name);
}

public sealed record ModbusPointPreviewRow(string Address, string Name, string Format, string BitFields)
{
    public string Details => $"{Address} · {Name} · {Format}" + (BitFields.Length == 0 ? "" : "\n" + BitFields);
}

public sealed partial class ProtocolViewModel
{
    private readonly Dictionary<int, string> _monitorProducts = new();
    private readonly IModbusDeviceLibrary _deviceLibrary = deviceLibrary ?? ModbusDeviceLibrary.CreateDefault();
    private IReadOnlyDictionary<string, ModbusDevicePreset> _deviceCatalog = new Dictionary<string, ModbusDevicePreset>();
    private Task? _catalogLoad;
    private bool _catalogLoaded;
    private ModbusRtuFrame? _deviceDetailFrame;
    private string _deviceCatalogWarning = "";
    public string DeviceDefinitionsLabel => UiText.Get("ModbusObservedDefinitions", "Device definitions…");
    public Visibility DeviceDefinitionsVisibility => SelectedViewIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
    public string DeviceDefinitionsSummary => UiText.Format("ModbusObservedDefinitionsSummary", "Products linked to {0} device IDs", _monitorProducts.Count);
    public string DeviceValuesLabel => UiText.Get("ModbusObservedValues", "Values by device definition");
    public string DeviceValuesHeading { get; private set; } = "";
    public string DeviceValuesHint { get; private set; } = "";
    public IReadOnlyList<ModbusObservedValueRow> DeviceValues { get; private set; } = [];
    public Visibility DeviceValuesVisibility => DeviceValuesHeading.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    public Visibility DeviceValueRowsVisibility => DeviceValues.Count == 0 ? Visibility.Collapsed : Visibility.Visible;

    internal ModbusReadReview? CreateReadReview()
    {
        if (DeviceValues.Count == 0 || _deviceDetailFrame is not { UnitId: byte id, ReadMatch: { } match } frame ||
            !_monitorProducts.TryGetValue(id, out var key) || !_deviceCatalog.TryGetValue(key, out var product)) return null;
        return new(frame, match, product.Definition, _displaySource);
    }

    public void ReportDeviceDefinitionsError() =>
        Status = UiText.Get("ModbusObservedOpenError", "Could not open device definitions. See Health diagnostics.");

    public Dictionary<int, string>? GetMonitorProducts() => _monitorProducts.Count == 0 ? null : new(_monitorProducts);

    public void RestoreMonitorProducts(IReadOnlyDictionary<int, string>? products)
    {
        LinkRevision++;
        _monitorProducts.Clear();
        if (products is not null)
            foreach (var (unitId, productId) in products)
                if (unitId is >= 1 and <= 247 && (productId == "ee071" || Guid.TryParseExact(productId, "N", out _)))
                    _monitorProducts.Add(unitId, productId);
        MonitorProductsChanged();
        EnsureMonitorProductsLoaded();
    }

    public IEnumerable<ModbusMonitorProductRow> GetMonitorProductRows() => _monitorProducts.OrderBy(pair => pair.Key)
        .Select(pair => new ModbusMonitorProductRow(pair.Key, _deviceCatalog.TryGetValue(pair.Value, out var product)
            ? product.Label : UiText.Get("ModbusObservedMissingProduct", "Product file unavailable")));

    public void AssignMonitorProduct(int unitId, ModbusDevicePreset product)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(unitId, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(unitId, 247);
        if (!_deviceCatalog.ContainsKey(product.Id)) throw new InvalidOperationException("The product is no longer in the library.");
        _monitorProducts[unitId] = product.Id;
        LinkRevision++;
        MonitorProductsChanged();
    }

    public void RemoveMonitorProduct(int unitId)
    {
        if (!_monitorProducts.Remove(unitId)) return;
        LinkRevision++;
        MonitorProductsChanged();
    }

    public async Task<ModbusDeviceLibraryResult> LoadMonitorCatalogAsync()
    {
        if (_catalogLoad is { IsCompleted: false } loading) await loading;
        else await (_catalogLoad = LoadMonitorCatalogCoreAsync());
        return new(_deviceCatalog.Values.ToArray(), _deviceCatalogWarning);
    }

    public async Task<ModbusDevicePreset> ImportMonitorProductAsync(string path, CancellationToken token = default)
    {
        var names = _deviceCatalog.Values.Select(item => item.Definition.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var json = await ModbusDeviceLibrary.ReadImportFileAsync(path, token, names);
        var saved = await _deviceLibrary.SaveAsync(json, null, token);
        var catalog = new Dictionary<string, ModbusDevicePreset>(_deviceCatalog) { [saved.Id] = saved };
        _deviceCatalog = catalog;
        MonitorProductsChanged();
        return saved;
    }

    private async Task LoadMonitorCatalogCoreAsync()
    {
        try
        {
            var result = await _deviceLibrary.LoadAsync(CancellationToken.None);
            _deviceCatalog = result.Items.ToDictionary(item => item.Id);
            _deviceCatalogWarning = result.Warning;
        }
        catch (Exception ex)
        {
            RuntimeDiagnostics.RecordError("Protocol.DeviceDefinitions", ex);
            _deviceCatalogWarning = UiText.Format("ModbusObservedCatalogError", "Couldn't load products: {0}", ex.Message);
        }
        _catalogLoaded = true;
        MonitorProductsChanged();
    }

    private void EnsureMonitorProductsLoaded()
    {
        if (SelectedViewIndex == 1 && _monitorProducts.Count > 0 && !_catalogLoaded && _catalogLoad is null)
            _catalogLoad = LoadMonitorCatalogCoreAsync();
    }

    private void MonitorProductsChanged()
    {
        OnPropertyChanged(nameof(DeviceDefinitionsSummary));
        RequestRows.Clear();
        if (IsVisible && IsRequestSummary) Refresh(force: true);
        UpdateMonitorValues(force: true);
    }

    private void UpdateMonitorValues(bool force = false)
    {
        var frame = SelectedViewIndex == 1 ? _selectedFrame?.Frame as ModbusRtuFrame : null;
        if (!force && ReferenceEquals(frame, _deviceDetailFrame)) return;
        _deviceDetailFrame = frame;
        DeviceValuesHeading = DeviceValuesHint = "";
        DeviceValues = [];
        if (frame is { Status: ModbusFrameStatus.Decoded, Direction: ProtocolDirection.Rx,
            Kind: ModbusFrameKind.Response or ModbusFrameKind.RequestOrResponse,
            FunctionCode: 1 or 2 or 3 or 4 or 23, UnitId: byte unitId } && _monitorProducts.TryGetValue(unitId, out var productId))
        {
            if (_deviceCatalog.TryGetValue(productId, out var product))
            {
                DeviceValuesHeading = product.Definition.Name;
                if (frame.ReadMatch is { } match)
                {
                    DeviceValuesHint = UiText.Format("ModbusObservedRange", "Wire address {0}",
                        ModbusObservedValues.RangeText(match.Address, match.Quantity));
                    DeviceValues = ModbusObservedValues.Decode(frame, match, product.Definition);
                }
                else DeviceValuesHint = UiText.Get("ModbusObservedNoMatch", "Matching request unavailable. Use the raw values below.");
            }
            else
            {
                DeviceValuesHeading = DeviceValuesLabel;
                DeviceValuesHint = _catalogLoaded
                    ? UiText.Get("ModbusObservedMissingProduct", "Product file unavailable")
                    : UiText.Get("ModbusObservedLoading", "Loading device definitions…");
            }
        }
        ValueInterpreter.HasDeviceValues = DeviceValues.Count > 0;
        OnPropertyChanged(nameof(DeviceValuesHeading));
        OnPropertyChanged(nameof(DeviceValuesHint));
        OnPropertyChanged(nameof(DeviceValues));
        OnPropertyChanged(nameof(DeviceValuesVisibility));
        OnPropertyChanged(nameof(DeviceValueRowsVisibility));
    }
}

using System.Collections.ObjectModel;
using System.Text.Json;
using SerialMonitor.Core.Modbus;
using SerialMonitor.WinUI.Services;

namespace SerialMonitor.WinUI.ViewModels;

public sealed partial class ModbusSensorViewModel
{
    private readonly IModbusDeviceLibrary _library;
    private Task? _initialization;
    private string? _requestedProductId;
    private bool _restorePending;
    private static string MissingProductMessage =>
        Infrastructure.UiText.Get("TabProductMissing", "Saved product missing. Select a simulator product.");

    internal string? InitialProductId
    {
        get => _requestedProductId;
        set
        {
            _requestedProductId = value;
            _restorePending = true;
            if (CanManage && (_initialization is not null || Products.Count > 0))
                RestoreSelection();
        }
    }
    internal string? ProfileProductId => _restorePending ? _requestedProductId : SelectedProduct?.Id;

    private void RestoreSelection()
    {
        var product = _requestedProductId is null ? Products.FirstOrDefault()
            : Products.FirstOrDefault(p => p.Id == _requestedProductId);
        SelectedProduct = product;
        _restorePending = product is null && _requestedProductId is not null;
        if (_restorePending) Feedback = MissingProductMessage;
        else if (Feedback == MissingProductMessage) Feedback = "";
    }
    internal event Action? LibraryChanged;
    private bool _libraryBusy;
    private ModbusDevicePreset? _selectedProduct;
    private string _feedback = "";
    public ObservableCollection<ModbusDevicePreset> Products { get; } = [];
    private IReadOnlyList<ModbusDevicePointRow> _points = [];
    public IReadOnlyList<ModbusDevicePointRow> Points { get => _points; private set => SetProperty(ref _points, value); }
    public bool CanManage => !IsBusy && !_libraryBusy;
    public bool CanManageSelected => CanManage && SelectedProduct is not null;
    public bool HasSelectedProduct => SelectedProduct is not null;
    public bool CanDeleteSelected => CanManageSelected && SelectedProduct?.IsBuiltIn == false;
    public string Feedback { get => _feedback; private set => SetProperty(ref _feedback, value); }
    public string HeaderText => Status.StartsWith("응답 중지:", StringComparison.Ordinal) ? Status :
        !string.IsNullOrWhiteSpace(Feedback) ? Feedback :
        !IsBusy && !string.IsNullOrWhiteSpace(AvailabilityHint) ? AvailabilityHint : Status;
    public string ProductSummary => _definition is null ? "제품을 선택하거나 제품 관리에서 추가하세요." :
        $"장치 ID {_definition.UnitId} · " + (_testSnapshot is null
            ? $"{_definition.Points.Count}개 항목 · 응답 지연 {_definition.ResponseDelayMs} ms"
            : $"{TestStatus} · 기본 지연 {_definition.ResponseDelayMs} ms");
    public string ProductSource => _definition?.Source ?? "";
    public const string SupportedFunctions = "읽기: FC01 코일, FC02 입력 비트, FC03 보유 레지스터, FC04 입력 레지스터\n쓰기: FC05/06 한 개 쓰기, FC15/16 여러 개 쓰기\nFC22 (0x16): 마스크로 비트 변경\nFC23 (0x17): 레지스터 쓰기 후 읽기\n값: 비트, 16/32비트 정수, Float32, 배율·바이트/워드 순서\n\n선택한 장치 ID 하나에 응답해요. 쓰기 결과는 메모리에 반영되고 다시 시작하면 초기값으로 돌아가요.\n\n응답 시험: 다음 요청 한 번에 추가 지연, 응답 누락, CRC 오류, 예외 02·06 중 하나를 적용해요.\n\n통신: 응답 전 최소 프레임 간격을 기다려요. Windows·USB 수신 시각으로는 실제 바이트 사이 간격이나 RS-485 방향 전환 시간을 검증할 수 없어요. 정밀 타이밍 시험은 별도 장비로 확인하세요.\n\n미지원: 진단·장치 식별·파일·FIFO·사용자 정의 기능, 문자열 자료형, 값 자동 변화.";

    public ModbusDevicePreset? SelectedProduct
    {
        get => _selectedProduct;
        set
        {
            if (!CanManage || ReferenceEquals(_selectedProduct, value)) return;
            if (_restorePending && Feedback == MissingProductMessage) Feedback = "";
            _restorePending = false;
            _selectedProduct = value; OnPropertyChanged();
            Json = value?.Json ?? "";
            if (value is not null) Validate();
            else { _definition = null; Points = []; OnPropertyChanged(nameof(ProductSummary)); OnPropertyChanged(nameof(ProductSource)); }
            RefreshManagement(); Refresh();
        }
    }

    public Task InitializeLibraryAsync() => _initialization ??= ReloadLibraryAsync();
    public async Task ReloadLibraryAsync()
    {
        if (!CanManage) return;
        var selectedId = SelectedProduct?.Id;
        _libraryBusy = true; RefreshManagement(); Refresh();
        try
        {
            var result = await _library.LoadAsync(CancellationToken.None);
            Products.Clear(); foreach (var item in result.Items) Products.Add(item);
            _libraryBusy = false;
            Feedback = result.Warning;
            if (_restorePending) RestoreSelection();
            else SelectedProduct = Products.FirstOrDefault(p => p.Id == selectedId) ?? Products.FirstOrDefault();
        }
        catch (Exception ex) { Feedback = "제품 목록을 불러오지 못했어요: " + ex.Message; }
        finally { _libraryBusy = false; RefreshManagement(); Refresh(); }
    }

    public Task SaveProductAsync(string json, ModbusDevicePreset? previous = null) =>
        SaveProductCoreAsync(() => Task.FromResult(json), previous, CancellationToken.None);

    public Task ImportProductAsync(string path, CancellationToken token = default) => !CanManage ? Task.CompletedTask :
        SaveProductCoreAsync(() => ModbusDeviceLibrary.ReadImportFileAsync(path, token, ProductNames()), null, token);

    private async Task SaveProductCoreAsync(Func<Task<string>> prepare, ModbusDevicePreset? previous, CancellationToken token)
    {
        if (!CanManage) throw new InvalidOperationException("응답을 중지한 뒤 제품을 편집하세요.");
        _libraryBusy = true; RefreshManagement(); Refresh();
        try
        {
            var saved = await _library.SaveAsync(await prepare(), previous, token);
            LibraryChanged?.Invoke();
            var index = previous is null ? -1 : Products.IndexOf(previous);
            if (index >= 0) Products[index] = saved; else Products.Add(saved);
            _libraryBusy = false; SelectedProduct = saved;
            Feedback = $"‘{saved.Definition.Name}’을 제품 목록에 저장했어요.";
        }
        finally { _libraryBusy = false; RefreshManagement(); Refresh(); }
    }

    public Task DuplicateProductAsync() => SelectedProduct is { } product
        ? SaveProductAsync(UniqueCopyJson(product.Json)) : Task.CompletedTask;

    public async Task DeleteProductAsync()
    {
        if (!CanDeleteSelected || SelectedProduct is not { } product) return;
        _libraryBusy = true; RefreshManagement(); Refresh();
        try
        {
            await _library.DeleteAsync(product, CancellationToken.None);
            LibraryChanged?.Invoke();
            Products.Remove(product); _libraryBusy = false; SelectedProduct = Products.FirstOrDefault();
            Feedback = $"‘{product.Definition.Name}’을 목록에서 삭제했어요.";
        }
        finally { _libraryBusy = false; RefreshManagement(); Refresh(); }
    }

    public string GetEditorJson(bool createNew)
    {
        if (!createNew && SelectedProduct is { } product)
            return product.IsBuiltIn ? UniqueCopyJson(product.Json) : product.Json;
        return JsonSerializer.Serialize(new ModbusSensorDefinition
        {
            SchemaVersion = 1, Name = ModbusDeviceLibrary.UniqueName("새 장치", ProductNames()), UnitId = 1,
            Points = [new() { Name = "설정값", Area = 3, Address = 0, InitialValue = "0", Writable = true }]
        }, ModbusDeviceLibrary.JsonOptions);
    }

    private HashSet<string> ProductNames() => Products.Select(p => p.Definition.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private string UniqueCopyJson(string json)
    {
        var definition = ModbusSensorDefinition.Parse(json);
        definition.Name = ModbusDeviceLibrary.UniqueName(definition.Name, ProductNames(), copy: true);
        return ModbusDeviceLibrary.Serialize(definition);
    }

    public void ShowFeedback(string text) => Feedback = text;
    public void ClearFeedback() => Feedback = "";
    private void RefreshManagement()
    {
        OnPropertyChanged(nameof(CanManage)); OnPropertyChanged(nameof(CanManageSelected)); OnPropertyChanged(nameof(CanDeleteSelected)); OnPropertyChanged(nameof(HasSelectedProduct));
    }

    private void UpdateProductPreview()
    {
        _liveSession = null; _liveSnapshot = null; _hasRun = false;
        SelectedPoint = null;
        Points = _definition?.Points.Select((p, index) => new ModbusDevicePointRow(index, p)).ToArray() ?? [];
        OnPropertyChanged(nameof(ValueColumnHeader));
        OnPropertyChanged(nameof(TestTarget));
        RefreshLiveValues();
        OnPropertyChanged(nameof(ProductSummary)); OnPropertyChanged(nameof(ProductSource));
    }
}

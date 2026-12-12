using System.Globalization;
using SerialMonitor.WinUI.Services;

namespace SerialMonitor.WinUI.ViewModels;

public sealed partial class ModbusSensorViewModel
{
    private ModbusResponseTest? _testSnapshot;
    private bool _testRunning;
    private int _testModeIndex;
    private string _testDelayText = "200";
    public IReadOnlyList<string> TestModes { get; } = ["추가 지연", "응답 누락", "CRC 오류", "예외 02", "예외 06"];
    public int TestModeIndex
    {
        get => _testModeIndex;
        set
        {
            if (value < 0 || value >= TestModes.Count || !SetProperty(ref _testModeIndex, value)) return;
            OnPropertyChanged(nameof(CanEditTestDelay));
            OnPropertyChanged(nameof(TestDelayText));
            OnPropertyChanged(nameof(TestDelayPlaceholder));
            OnPropertyChanged(nameof(TestHint));
            OnPropertyChanged(nameof(CanArmTest));
        }
    }
    public string TestDelayText
    {
        get => IsDelayTest ? _testDelayText : string.Empty;
        set
        {
            if (!IsDelayTest || !SetProperty(ref _testDelayText, value)) return;
            OnPropertyChanged(nameof(TestHint));
            OnPropertyChanged(nameof(CanArmTest));
        }
    }
    private ModbusResponseTestMode TestMode => (ModbusResponseTestMode)TestModeIndex;
    private bool IsDelayTest => TestMode == ModbusResponseTestMode.Delay;
    public string TestDelayPlaceholder => IsDelayTest ? $"1~{ModbusResponseTest.MaximumDelayMs}" : "적용 안 함";
    public bool CanEditTestDelay => IsDelayTest && CanEditTest;
    public string TestTarget => _definition is null ? "제품을 선택하세요." :
        $"장치 ID {_definition.UnitId} · 기본 지연 {_definition.ResponseDelayMs} ms";
    private int Delay => int.TryParse(TestDelayText, NumberStyles.None, CultureInfo.InvariantCulture, out var ms)
        && ms is >= 1 and <= ModbusResponseTest.MaximumDelayMs ? ms : 0;
    public bool CanEditTest => _testSnapshot is null or { Phase: ModbusResponseTestPhase.Completed };
    public bool CanArmTest => _testRunning && CanEditTest && (!IsDelayTest || Delay > 0);
    public bool CanCancelTest => _testSnapshot?.Phase == ModbusResponseTestPhase.Waiting;
    public string TestHint => TestMode switch
    {
        ModbusResponseTestMode.Drop => "응답만 생략해요. 쓰기는 정상 처리해요.",
        ModbusResponseTestMode.InvalidCrc => "응답 CRC만 바꿔요. 쓰기는 정상 처리해요.",
        ModbusResponseTestMode.IllegalAddress => "주소 오류(02)를 보내고 값은 유지해요.",
        ModbusResponseTestMode.Busy => "장치 사용 중(06)을 보내고 값은 유지해요.",
        _ when Delay == 0 => $"1~{ModbusResponseTest.MaximumDelayMs} 사이의 정수를 입력하세요.",
        _ => "제품의 기본 지연에 입력한 시간을 더해요."
    };
    public string TestStatus
    {
        get
        {
            if (!_testRunning) return "응답을 시작한 뒤 시험을 예약하세요.";
            if (_testSnapshot is not { } test) return "다음 요청 한 번에만 적용해요.";
            var name = test.Mode == ModbusResponseTestMode.Delay ? $"추가 지연 {test.DelayMs} ms" : TestModes[(int)test.Mode];
            return test.Phase switch
            {
                ModbusResponseTestPhase.Waiting => $"시험 대기 · {name}",
                ModbusResponseTestPhase.Applying => $"시험 중 · {name}",
                _ => $"시험 완료 · {name} 1회"
            };
        }
    }
    public void ArmResponseTest()
    {
        if (CanArmTest) _liveSession?.TryArmResponseTest(TestMode, IsDelayTest ? Delay : 0);
        RefreshResponseTest();
    }
    public void CancelResponseTest()
    {
        _liveSession?.TryCancelResponseTest();
        RefreshResponseTest();
    }
    private void RefreshResponseTest()
    {
        var running = IsBusy && _liveSession?.IsRunning == true;
        var snapshot = running ? _liveSession?.ResponseTest : null;
        if (running == _testRunning && ReferenceEquals(snapshot, _testSnapshot)) return;
        _testRunning = running;
        _testSnapshot = snapshot;
        OnPropertyChanged(nameof(TestStatus));
        OnPropertyChanged(nameof(CanEditTest));
        OnPropertyChanged(nameof(CanEditTestDelay));
        OnPropertyChanged(nameof(CanArmTest));
        OnPropertyChanged(nameof(CanCancelTest));
        OnPropertyChanged(nameof(ProductSummary));
    }
}

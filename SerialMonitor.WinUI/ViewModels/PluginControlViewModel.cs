using Microsoft.UI.Xaml;
using SerialMonitor.Core.Automation;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Services;

namespace SerialMonitor.WinUI.ViewModels;

public sealed class PluginControlViewModel : ViewModelBase
{
    private readonly AutomationScopeStore _store;
    private readonly Action _cancel;
    private string _notice = "권한을 불러오는 중…";
    private bool _ready;
    private bool _needsSave;
    private string _activity = "";
    private string _history = "";
    private AutomationActivity? _latest;

    internal AutomationAccess Access { get; } = new() { Scope = AutomationScope.Blocked };
    internal Task Loaded { get; }
    internal Task PendingSave { get; private set; } = Task.CompletedTask;
    // Fresh on every open, including reopening the same persisted tab.
    public string InstanceId { get; } = $"instance-{Environment.ProcessId}-{Guid.NewGuid():N}";
    public string Notice { get => _notice; private set => SetProperty(ref _notice, value); }
    public string Activity { get => _activity; private set => SetProperty(ref _activity, value); }
    public string History { get => _history; private set => SetProperty(ref _history, value); }
    public AsyncRelayCommand RetrySaveCommand { get; }
    public Visibility RetryVisibility => _needsSave ? Visibility.Visible : Visibility.Collapsed;

    public bool Ready
    {
        get => _ready;
        private set
        {
            if (SetProperty(ref _ready, value)) RetrySaveCommand.NotifyCanExecuteChanged();
        }
    }

    private void SetNeedsSave(bool value)
    {
        if (_needsSave == value) return;
        _needsSave = value;
        OnPropertyChanged(nameof(RetryVisibility));
        RetrySaveCommand.NotifyCanExecuteChanged();
    }

    public IReadOnlyList<string> Scopes { get; } = new[]
    {
        "모두 차단", "읽기 전용", "조회 및 수신 캡처", "전체 제어"
    };

    internal Action<AutomationScope>? OnScopeChanged { get; set; }
    private bool _inheritedScope;

    internal void ApplyWindowScope(AutomationScope scope)
    {
        _inheritedScope = true;
        var previous = Access.Scope;
        Access.Scope = scope;
        if (scope < previous) _cancel();
        OnPropertyChanged(nameof(ScopeIndex));
        OnPropertyChanged(nameof(Description));
        Notice = $"현재 창 · {Scopes[(int)scope]}";
    }

    public int ScopeIndex
    {
        get => (int)Access.Scope;
        set
        {
            if (!Ready || !Enum.IsDefined((AutomationScope)value)) return;
            if (value == ScopeIndex)
            {
                if (_needsSave) SaveCurrentScope();
                return;
            }

            var previous = Access.Scope;
            Access.Scope = (AutomationScope)value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(Description));
            if (Access.Scope < previous) _cancel();
            OnScopeChanged?.Invoke(Access.Scope);
            SaveCurrentScope();
        }
    }

    public string Description => Access.Scope switch
    {
        AutomationScope.Blocked => "이 GUI로 들어오는 모든 자동화 요청을 차단합니다.",
        AutomationScope.ReadOnly => "상태, 명령, 시퀀스, 기존 수신 결과만 조회합니다. 새 캡처와 장치 송신은 차단합니다.",
        AutomationScope.Receive => "조회와 새 수신 캡처·취소를 허용합니다. 장치 송신과 설정 변경은 차단합니다.",
        _ => "연결·설정 변경, 장치 송신, Modbus 요청, 시퀀스 편집·실행을 허용합니다."
    };

    internal PluginControlViewModel(AutomationScopeStore store, Action cancel)
    {
        _store = store;
        _cancel = cancel;
        RetrySaveCommand = new AsyncRelayCommand(SaveCurrentScope, () => Ready && _needsSave);
        Loaded = LoadAsync();
    }

    private async Task LoadAsync()
    {
        try
        {
            var scope = await Task.Run(_store.Load);
            if (!_inheritedScope) Access.Scope = scope;
            Notice = $"현재 창 · {Scopes[ScopeIndex]}  /  새 창 · 같은 권한 적용";
        }
        catch (Exception ex)
        {
            RuntimeDiagnostics.RecordError("Automation.Scope.Load", ex);
            Notice = "현재 창 · 모두 차단  /  설정 읽기 실패 · 차단 권한을 다시 저장하세요.";
            SetNeedsSave(true);
        }
        OnPropertyChanged(nameof(ScopeIndex));
        OnPropertyChanged(nameof(Description));
        Ready = true;
    }

    // A retry only persists the active scope. It must never reapply or relax access.
    private Task SaveCurrentScope() => PendingSave = SaveAsync(Access.Scope);

    private async Task SaveAsync(AutomationScope scope)
    {
        Ready = false;
        var current = $"현재 창 · {Scopes[(int)scope]}";
        Notice = $"{current}  /  저장 중…";
        try
        {
            await Task.Run(() => _store.Save(scope));
            SetNeedsSave(false);
            Notice = $"{current}  /  저장 완료 · 새 창에도 적용됩니다.";
        }
        catch (Exception ex)
        {
            RuntimeDiagnostics.RecordError("Automation.Scope.Save", ex);
            SetNeedsSave(true);
            Notice = $"{current}  /  저장 실패 · 새 창은 이전 설정을 사용합니다.";
        }
        finally { Ready = true; }
    }

    internal void Refresh(bool available, bool busy, string? sequenceProgress)
    {
        var count = Access.ActiveRequests;
        Activity = !available ? "자동화 연결 불가" :
            sequenceProgress ?? (busy ? "AI/CLI 제어 진행 중" :
            count > 0 ? $"요청 {count}건 처리 중" : "AI/CLI 요청 대기 중");
        var items = Access.Recent();
        if (items.Length == 0) { History = "아직 요청이 없습니다."; return; }
        if (ReferenceEquals(_latest, items[0])) return;
        _latest = items[0];
        History = string.Join(Environment.NewLine, items.Select(item =>
            $"{item.Time:HH:mm:ss}   {item.Operation}   {Result(item.Failure)}"));
    }

    private static string Result(string? code) => code switch
    {
        null => "성공",
        "permission_denied" => "차단 · 허용 범위 밖",
        "disconnected" => "실패 · 장치 연결 안 됨",
        "busy" => "실패 · 다른 작업 진행 중",
        "invalid_argument" => "실패 · 요청 형식 오류",
        "session_changed" or "session_mismatch" => "실패 · 연결 변경됨",
        "port_mismatch" => "실패 · 포트 불일치",
        "canceled" => "취소됨",
        "send_error" => "실패 · 송신 오류",
        "write_error" => "실패 · 캡처 저장 오류",
        "bus_busy" => "실패 · 버스 사용 중",
        "rx_gap" => "실패 · 수신 누락",
        "capture_unavailable" => "실패 · 캡처 조회 불가",
        "sequence_not_found" => "실패 · 시퀀스 없음",
        "profile_conflict" => "실패 · 다른 창에서 프로필 변경",
        "operation_failed" => "실패 · 자동화 처리 오류",
        "sequence_failed" => "실패 · 시퀀스 실행 오류",
        _ => $"실패 · {code}"
    };
}

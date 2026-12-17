using Microsoft.UI.Xaml;
using SerialMonitor.Core.Automation;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Services;

namespace SerialMonitor.WinUI.ViewModels;

internal sealed class WindowAutomationPolicy : ViewModelBase
{
    private readonly AutomationScopeStore _store;
    internal AutomationScopeState Permissions { get; } = new() { Scope = AutomationScope.Blocked };
    internal event Action? Restricted;
    private string _notice = "권한을 불러오는 중…";
    private bool _ready;
    private bool _needsSave;
    internal Task Loaded { get; }
    internal Task PendingSave { get; private set; } = Task.CompletedTask;
    public string Notice { get => _notice; private set => SetProperty(ref _notice, value); }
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

    public int ScopeIndex
    {
        get => (int)Permissions.Scope;
        set
        {
            if (!Ready || !Enum.IsDefined((AutomationScope)value)) return;
            if (value == ScopeIndex)
            {
                if (_needsSave) SaveCurrentScope();
                return;
            }

            Ready = false;
            var previous = Permissions.Scope;
            Permissions.Scope = (AutomationScope)value;
            if (Permissions.Scope < previous) Restricted?.Invoke();
            OnPropertyChanged();
            OnPropertyChanged(nameof(Description));
            SaveCurrentScope();
        }
    }

    public string Description => Permissions.Scope switch
    {
        AutomationScope.Blocked => "이 GUI로 들어오는 모든 자동화 요청을 차단합니다.",
        AutomationScope.ReadOnly => "상태, 명령, 시퀀스, 기존 수신 결과만 조회합니다. 새 캡처와 장치 송신은 차단합니다.",
        AutomationScope.Receive => "조회와 새 수신 캡처·취소를 허용합니다. 장치 송신과 설정 변경은 차단합니다.",
        _ => "연결·설정 변경, 장치 송신, Modbus 요청, 시퀀스 편집·실행을 허용합니다."
    };

    internal WindowAutomationPolicy(AutomationScopeStore store)
    {
        _store = store;
        RetrySaveCommand = new AsyncRelayCommand(SaveCurrentScope, () => Ready && _needsSave);
        Loaded = LoadAsync();
    }

    private async Task LoadAsync()
    {
        try
        {
            var scope = await Task.Run(_store.Load);
            Permissions.Scope = scope;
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
    private Task SaveCurrentScope() => PendingSave = SaveAsync(Permissions.Scope);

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
}

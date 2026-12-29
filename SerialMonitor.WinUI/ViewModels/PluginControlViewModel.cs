using System.ComponentModel;
using Microsoft.UI.Xaml;
using SerialMonitor.Core.Automation;
using SerialMonitor.WinUI.Infrastructure;

namespace SerialMonitor.WinUI.ViewModels;

public sealed class PluginControlViewModel : ViewModelBase
{
    private readonly WindowAutomationPolicy _policy;
    private readonly Action _cancel;
    private string _activity = "";
    private string _history = "";
    private AutomationActivity? _latest;

    internal AutomationAccess Access { get; }
    internal Task Loaded => _policy.Loaded;
    internal Task PendingSave => _policy.PendingSave;
    public string Notice => _policy.Notice;
    public string Description => _policy.Description;
    public bool Ready => _policy.Ready;
    public IReadOnlyList<string> Scopes => _policy.Scopes;
    public int ScopeIndex { get => _policy.ScopeIndex; set => _policy.ScopeIndex = value; }
    public AsyncRelayCommand RetrySaveCommand => _policy.RetrySaveCommand;
    public Visibility RetryVisibility => _policy.RetryVisibility;

    // Fresh on every open, including reopening the same persisted tab.
    // A share exposes this identifier to Linux. Local discovery carries the PID separately.
    public string InstanceId { get; } = $"instance-{Guid.NewGuid():N}";
    public string Activity { get => _activity; private set => SetProperty(ref _activity, value); }
    public string History { get => _history; private set => SetProperty(ref _history, value); }

    internal PluginControlViewModel(WindowAutomationPolicy policy, Action cancel)
    {
        _policy = policy;
        _cancel = cancel;
        Access = new(policy.Permissions);
        policy.Restricted += cancel;
        policy.PropertyChanged += PolicyChanged;
    }

    private void PolicyChanged(object? sender, PropertyChangedEventArgs args) => OnPropertyChanged(args.PropertyName);

    internal void Detach()
    {
        _policy.Restricted -= _cancel;
        _policy.PropertyChanged -= PolicyChanged;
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
        "busy" or "port_in_use" => "실패 · 다른 작업 진행 중",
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

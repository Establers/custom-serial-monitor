using Microsoft.UI.Xaml;
using SerialMonitor.Ssh;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;

namespace SerialMonitor.WinUI.ViewModels;

public sealed class PluginGuideViewModel : ViewModelBase
{
    private int _selectedPageIndex;
    private int _selectedClientIndex;
    private readonly BackgroundPathChecks _checks = new();
    private readonly ProjectNotesFolder _projectNotes = new(Environment.GetEnvironmentVariable("USERPROFILE"));
    private CancellationTokenSource? _discovery, _validation;
    private string _toolPath = Path.Combine(AppContext.BaseDirectory, "tools", "serialctl.exe");
    private string _actionStatus = "";

    internal const int LinuxSkillPage = 5;
    public IReadOnlyList<string> Pages { get; } = [UiText.Get("PluginWindowsStart", "Windows quick start"), "업데이트", "사용 예시", "문제 해결", "연결 상태와 외부 제어",
        UiText.Get("LinuxSkillPage", "Linux plugin")];
    public IReadOnlyList<string> Clients { get; } =
        ["Claude Code CLI", "Codex 데스크톱 · CLI", "GitHub Copilot CLI", "VS Code · Claude Code", "VS Code · Codex (MCP 대안)", "VS Code · GitHub Copilot"];

    private static readonly (PluginClient Client, string Name, string Instructions)[] LinuxOptions =
    [
        (PluginClient.Codex, "Codex CLI", "AGENTS.md"),
        (PluginClient.ClaudeCode, "Claude Code", "CLAUDE.md"),
        (PluginClient.CopilotCli, "GitHub Copilot CLI", ".github/copilot-instructions.md")
    ];
    private int _linuxClientIndex;
    public IReadOnlyList<string> LinuxClients { get; } = LinuxOptions.Select(option => option.Name).ToArray();
    public int LinuxClientIndex
    {
        get => _linuxClientIndex;
        set
        {
            if (value < 0 || value >= LinuxClients.Count || !SetProperty(ref _linuxClientIndex, value)) return;
            OnPropertyChanged(nameof(SetupSteps));
            OnPropertyChanged(nameof(LinuxRule));
            OnPropertyChanged(nameof(LinuxUpdate));
        }
    }
    private PluginClient LinuxClient => LinuxOptions[LinuxClientIndex].Client;
    internal LinuxSkillDestination LinuxDestination => LinuxClient == PluginClient.ClaudeCode
        ? LinuxSkillDestination.Claude : LinuxSkillDestination.Agents;
    public string LinuxAlternative => UiText.Get("LinuxAlternative", "Only if plugins or Git are unavailable.");
    public string LinuxRuleHeader => UiText.Get("LinuxRuleHeader", "Optional project instructions");
    public string LinuxUpdateHeader => UiText.Get("LinuxUpdateHeader", "Update the plugin");

    // null means no active share. The guide only reflects the confirmed permission.
    private bool? _sharedPortReadOnly;
    internal bool? SharedPortReadOnly
    {
        get => _sharedPortReadOnly;
        set
        {
            if (SetProperty(ref _sharedPortReadOnly, value) && SelectedPageIndex == LinuxSkillPage)
                OnPropertyChanged(nameof(SetupSteps));
        }
    }

    public int SelectedPageIndex
    {
        get => _selectedPageIndex;
        set { if (value >= 0 && value < Pages.Count && SetProperty(ref _selectedPageIndex, value)) Rebuild(refreshSteps: true); }
    }

    public int SelectedClientIndex
    {
        get => _selectedClientIndex;
        set { if (value is >= 0 and < 6 && SetProperty(ref _selectedClientIndex, value)) Rebuild(refreshSteps: true); }
    }

    public string ToolPath
    {
        get => _toolPath;
        set
        {
            if (!SetProperty(ref _toolPath, value)) return;
            _discovery?.Cancel();
            Rebuild();
        }
    }

    public string ActionStatus { get => _actionStatus; set => SetProperty(ref _actionStatus, value); }
    public string ProjectNotesPath => _projectNotes.DirectoryPath;
    internal Task<string> PrepareProjectNotesAsync() => _checks.RunAsync(_projectNotes.EnsureDirectory, CancellationToken.None);

    public Visibility ControlVisibility => SelectedPageIndex == 4 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility LinuxSkillVisibility => SelectedPageIndex == LinuxSkillPage ? Visibility.Visible : Visibility.Collapsed;
    public Visibility LinuxShortcutVisibility => SelectedPageIndex == LinuxSkillPage ? Visibility.Collapsed : Visibility.Visible;
    public Visibility SetupVisibility => SelectedPageIndex is not (2 or 4 or LinuxSkillPage) ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ToolPathVisibility => SelectedPageIndex == 3 || (SelectedPageIndex != LinuxSkillPage && SelectedClientIndex == (int)PluginClient.CodexVsCode)
        ? Visibility.Visible : Visibility.Collapsed;
    public Visibility PluginIntroVisibility => SelectedPageIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
    public string PageTitle => Pages[SelectedPageIndex];
    public string PageDescription => SelectedPageIndex switch
    {
        LinuxSkillPage => UiText.Get("LinuxSkillIntro", "Includes serial control and SSH skills"),
        4 => "이 창에 들어오는 CLI·MCP·AI 요청을 관리합니다.",
        1 => "플러그인은 아래 명령으로, 앱은 설치 프로그램으로 업데이트하세요.",
        2 => "COM7과 status는 실제 포트와 장치 명령으로 바꾸세요.",
        3 => "전송 후 장치가 명령을 실행했는지 수신 내용으로 확인하세요.",
        _ => "연결 확인 중에는 Serial Monitor를 켜 두세요."
    };
    public string PathStatus { get; private set; } = "";
    // Path discovery can finish after navigation. Like SetupSteps, always
    // derive the instructions from the currently selected client and page.
    public IReadOnlyList<PluginGuideSection> Sections
    {
        get
        {
            var client = (PluginClient)SelectedClientIndex;
            var path = McpClientConfiguration.TryNormalizePath(ToolPath, out var normalized) ? normalized : null;
            return SelectedPageIndex switch
            {
                0 when !PluginClientConfiguration.SupportsPlugin(client) => CodexIdeFallback(path),
                1 => Updates(client, path),
                2 => Examples(),
                3 => Troubleshooting(path),
                _ => []
            };
        }
    }
    public Uri SourceUri => new(SelectedClientIndex switch
    {
        0 or 3 => "https://code.claude.com/docs/en/discover-plugins",
        1 => "https://developers.openai.com/plugins/build/plugins",
        2 => "https://docs.github.com/en/copilot/reference/copilot-cli-reference/cli-plugin-reference",
        4 => "https://learn.chatgpt.com/docs/extend/mcp?surface=cli",
        _ => "https://code.visualstudio.com/docs/agent-customization/agent-plugins"
    });

    public PluginGuideViewModel()
    {
        Rebuild();
        RefreshToolPath();
    }

    public void RefreshToolPath() => _ = DiscoverAsync();

    private async Task DiscoverAsync()
    {
        _discovery?.Cancel();
        using var request = _discovery = new CancellationTokenSource();
        try
        {
            var path = await _checks.RunAsync(() => McpClientConfiguration.FindToolPath(AppContext.BaseDirectory), request.Token);
            if (request.IsCancellationRequested) return;
            _toolPath = path;
            OnPropertyChanged(nameof(ToolPath));
            Rebuild();
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex) { RuntimeDiagnostics.RecordError("PluginGuide.Discover", ex); }
        finally { if (ReferenceEquals(_discovery, request)) _discovery = null; }
    }

    private bool _canDescribe;
    public bool CanDescribe { get => _canDescribe; private set => SetProperty(ref _canDescribe, value); }

    public void CheckCompatibility()
    {
        if (!CanDescribe || !McpClientConfiguration.TryNormalizePath(ToolPath, out var path)) return;
        _validation?.Cancel();
        PathStatus = "CLI 기능 확인 중…";
        OnPropertyChanged(nameof(PathStatus));
        _ = CheckPathAsync(path, describe: true);
    }

    public void StopInspection()
    {
        _validation?.Cancel();
        _discovery?.Cancel();
    }
    public void RefreshInspection() => Rebuild();

    private async Task CheckPathAsync(string path, bool describe = false)
    {
        using var request = _validation = new CancellationTokenSource();
        CanDescribe = false;
        var valid = false;
        try
        {
            await Task.Delay(180, request.Token);
            var version = await _checks.RunAsync(() => SerialCtlInspection.Inspect(path), request.Token);
            request.Token.ThrowIfCancellationRequested();
            valid = true;
            var result = describe
                ? await Task.Run(() => SerialCtlInspection.DescribeAsync(path, request.Token), request.Token)
                : $"serialctl {version} · 실행 파일 확인됨 · 기능 호환성 미확인";
            if (!request.IsCancellationRequested) PathStatus = result;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (request.IsCancellationRequested) return;
            PathStatus = ex switch
            {
                FileNotFoundException => "파일이 없습니다. 설치 폴더의 tools\\serialctl.exe를 확인하세요.",
                BadImageFormatException => "올바른 Windows 실행 파일이 아닙니다.",
                TimeoutException or OperationCanceledException => "확인 시간 초과",
                InvalidDataException when !valid => ex.Message,
                _ => "확인 실패 · 실행 권한과 describe 지원 여부를 확인하세요."
            };
        }
        finally
        {
            if (ReferenceEquals(_validation, request))
            {
                _validation = null;
                CanDescribe = valid;
                OnPropertyChanged(nameof(PathStatus));
            }
        }
    }

    private void Rebuild(bool refreshSteps = false)
    {
        _validation?.Cancel();
        CanDescribe = false;
        var valid = McpClientConfiguration.TryNormalizePath(ToolPath, out var path);
        PathStatus = !valid ? "Windows .exe 절대 경로를 따옴표 없이 입력하세요. 설치 안내는 계속 표시됩니다."
            : "실행 파일 위치 확인 중…";
        if (valid) _ = CheckPathAsync(path);
        ActionStatus = "";
        // Tool discovery can finish after a Linux share changes. Neither
        // installation instructions nor share permissions depend on that path.
        if (refreshSteps) OnPropertyChanged(nameof(SetupSteps));
        foreach (var property in new[] { nameof(Sections), nameof(ControlVisibility), nameof(LinuxSkillVisibility), nameof(LinuxShortcutVisibility), nameof(PageTitle), nameof(PageDescription), nameof(SetupVisibility), nameof(ToolPathVisibility), nameof(PluginIntroVisibility), nameof(PathStatus), nameof(SourceUri) })
            OnPropertyChanged(property);
    }

    public IReadOnlyList<PluginGuideSnippet> SetupSteps => SelectedPageIndex switch
    {
        LinuxSkillPage => LinuxSteps(),
        0 when PluginClientConfiguration.SupportsPlugin((PluginClient)SelectedClientIndex) =>
            WindowsSteps((PluginClient)SelectedClientIndex),
        _ => []
    };

    private PluginGuideSnippet[] LinuxSteps() =>
    [
        new(UiText.Get("LinuxSkillGuideInstall", "1. Install in the Linux terminal"),
            PluginClientConfiguration.InstallCommands(LinuxClient),
            UiText.Get("LinuxSkillGuideAccount", "Use the agent account. If Python 3 is missing, the app downloads it at first sharing."),
            UiText.Get("SshAgentCopy", "Copy command")),
        new(SharedPortReadOnly is null
                ? UiText.Get("LinuxSkillGuideShare", "2. Share over SSH and open a new chat")
                : UiText.Get("LinuxSharedTitle", "2. Ask in a new chat"),
            SharedPortReadOnly == true
                ? UiText.Get("LinuxReadOnlyPrompt", "Check the board version using only saved RX from this boot in Serial Monitor.")
                : UiText.Get("LinuxSkillPrompt", "Check the board version via Serial Monitor and show the actual RX."),
            SharedPortReadOnly switch
            {
                true => UiText.Get("LinuxReadOnlyHint", "Read-only access covers port status and saved captures."),
                false => UiText.Get("LinuxSendHint", "Send only verified board commands and check the RX."),
                null => UiText.Get("LinuxSkillGuideTest", "Share to the same account. Sending commands requires permission.")
            },
            UiText.Get("LinuxCopyExample", "Copy example"))
    ];

    public PluginGuideSnippet LinuxRule => new(LinuxOptions[LinuxClientIndex].Instructions,
        UiText.Get("LinuxRule", "Use serial-monitor-ssh for board versions, UART RX and board shell requests. Do not send for source checks or builds alone."),
        UiText.Get("LinuxRuleHint", "If the agent misses the skill, add this rule to the file once."),
        UiText.Get("LinuxCopyRule", "Copy rule"));

    public PluginGuideSnippet LinuxUpdate => new(UiText.Get("LinuxUpdateCommands", "Linux terminal"),
        PluginClientConfiguration.UpdateCommands(LinuxClient),
        UiText.Get("LinuxSkillGuideRecheck", "Start a new chat after updating. Share again after reconnecting the board."),
        UiText.Get("SshAgentCopy", "Copy command"));

    private static PluginGuideSnippet[] WindowsSteps(PluginClient client)
    {
        var body = client switch
        {
            PluginClient.CopilotVsCode => "chat.plugins.enabled를 켜고 Copilot 대화에서 한 줄씩 실행하세요.",
            PluginClient.ClaudeVsCode => "Claude Code 확장 대화에서 한 줄씩 실행하세요.",
            _ => "PowerShell에서 실행하세요. 기본 CLI에는 Python이 필요 없습니다."
        };
        return
        [
            new("1. GitHub에서 설치", PluginClientConfiguration.InstallCommands(client), body, "명령 복사"),
            new("2. 연결 확인", "Serial Monitor의 serialctl CLI로 지원 기능과 탭별 연결 상태를 확인해 줘. 송신하거나 연결을 바꾸지 마.",
                "새 대화에 아래 요청을 붙여넣으세요.", "예시 복사")
        ];
    }

    private static IReadOnlyList<PluginGuideSection> Updates(PluginClient client, string? path)
    {
        if (!PluginClientConfiguration.SupportsPlugin(client)) return CodexIdeFallback(path);
        var updateBody = client switch
        {
            PluginClient.Codex => "Git 마켓플레이스를 갱신하고 설치 상태를 확인하세요. 이후 데스크톱 앱을 재시작하거나 CLI에서 새 세션을 시작합니다.",
            PluginClient.ClaudeCode => "플러그인을 갱신한 뒤 /reload-plugins 또는 새 세션으로 반영합니다.",
            PluginClient.ClaudeVsCode => "확장의 /plugin → Installed → Update now로 갱신하고 /reload-plugins를 실행하세요. 아래 명령은 Claude Code CLI가 설치된 경우에 사용할 수 있습니다.",
            _ => "아래 명령으로 플러그인을 갱신하고 새 세션을 시작하세요. VS Code에서는 설치에 사용한 화면에서 업데이트를 관리합니다."
        };
        return
        [
            new("플러그인 업데이트", updateBody,
                [new(client == PluginClient.CopilotVsCode ? "Copilot 대화 · 업데이트" : "PowerShell · 업데이트", PluginClientConfiguration.UpdateCommands(client))], []),
            PluginGuideSection.Text("프로그램 업데이트",
                "수집·시퀀스를 마치고 GUI와 MCP 연결을 종료하세요. 설치 프로그램으로 GUI와 serialctl.exe를 업데이트한 뒤 다시 연결하세요. 앱과 플러그인 버전은 달라도 됩니다."),
            PluginGuideSection.Text("기존 설치에서 전환",
                "플러그인 연결 확인 후 AI 도구에서 중복된 기존 skill이나 수동 MCP 등록만 정리하세요.")
        ];
    }

    private static IReadOnlyList<PluginGuideSection> Troubleshooting(string? path)
    {
        var sections = Limitations().ToList();
        if (path is not null)
        {
            sections.Add(new("지원 기능 확인", "실행 파일의 버전과 지원 기능을 확인합니다.",
                [new("PowerShell · 기능 조회", PluginClientConfiguration.DiscoveryCommand(path))], []));
            sections.Add(new("실행 파일을 찾지 못할 때",
                "자동 탐색 실패 시에만 경로를 지정하세요. 아래 명령을 실행한 PowerShell에서 codex, claude 또는 copilot을 시작하세요. 이미 실행 중인 앱에는 적용되지 않습니다.",
                [new("PowerShell · 실행 파일 지정", PluginClientConfiguration.TemporaryCliEnvironment(path))], []));
        }
        return sections;
    }

    private static IReadOnlyList<PluginGuideSection> CodexIdeFallback(string? path)
    {
        var sections = new List<PluginGuideSection>
        {
            PluginGuideSection.Text("Codex IDE 확장 · MCP 대안",
                "Codex IDE 확장에서는 기존 MCP 연결을 사용할 수 있습니다. 데스크톱·CLI와 설치 방식이 다를 수 있으므로 플러그인 skill은 지원되는 데스크톱 앱이나 CLI에서 사용하세요.")
        };
        if (path is null)
        {
            sections.Add(PluginGuideSection.Text("실행 파일 경로 확인", "MCP 설정을 보려면 serialctl.exe 절대 경로를 따옴표 없이 입력하세요."));
        }
        else
        {
            sections.Add(new("MCP 대안 · 직접 설정",
                "%USERPROFILE%\\.codex\\config.toml의 기존 serial-monitor 항목에 아래 설정을 합치세요. CODEX_HOME을 지정했다면 해당 폴더의 config.toml을 사용합니다. 같은 테이블을 중복 추가하거나 다른 설정을 덮어쓰지 마세요. 설정 후 확장을 재시작하고 GUI 상태 조회를 확인하세요.",
                [new("Codex config.toml", McpClientConfiguration.Configuration(McpClient.CodexVsCode, path))], []));
        }
        return sections;
    }
    private static IReadOnlyList<PluginGuideSection> Examples() =>
    [
        new("01  상태 명령을 보내고 응답 해석", "포트·통신 속도·명령·줄 끝·수집 시간을 지정하세요.",
        [new("AI 요청 복사", "Serial Monitor 플러그인의 현재 지원 기능을 확인하고 GUI와 저장 명령을 조회해줘. 여러 GUI가 있으면 먼저 대상 instanceId를 확인해줘. 대상 GUI가 미연결이면 COM7, 115200 baud로 연결하고, 다른 포트에 이미 연결돼 있으면 임의로 바꾸지 마. COM7에 status를 text/CRLF로 한 번 보내고 serial_send_and_capture로 2000ms 동안 모든 RX를 읽어줘. captureStatus, droppedBytes, serialErrors, rxGapDetected를 확인하고 실제 RX를 근거로 결과를 설명해줘. page.hasMore가 true이면 serial_read_capture의 nextOffset으로 필요한 다음 페이지도 읽어줘. 결과가 불확실하면 TX를 자동 재시도하지 마.")], []),
        new("02  추가 전송 없이 현상 관찰", "화면 일시정지·필터·Terminal/HEX 모드와 관계없이 새 RX를 수집합니다.",
        [new("AI 요청 복사", "현재 연결된 GUI의 serial_capture_rx로 5000ms 동안 새 RX만 수집해줘. 명령은 보내지 마. 출력이 섞일 수 있으니 실제 수신 순서로 읽고, 누락과 연결 오류를 확인해줘. 오류 발생 전후 흐름과 추가로 확인할 정보를 정리해줘.")], []),
        new("03  HEX 프로토콜 확인", "예시 바이트를 장치에 맞는 패킷으로 바꾸세요. HEX는 CR/LF 없이 지정한 바이트만 보냅니다.",
        [new("AI 요청 복사", "제품 문서의 유효한 요청 패킷이 AA 01 FF인 경우에만 진행해줘. 대상 GUI와 COM7 연결을 확인한 뒤 serial_send_and_capture에 command=AA 01 FF, txMode=hex, port=COM7, durationMs=3000을 사용해 한 번 전송해줘. serial_read_capture를 format=hex로 읽고 제품 문서를 기준으로 응답 바이트를 해석해줘. 불명확한 TX는 재시도하지 마.")], []),
        new("04  Terminal / HEX 모드 변경", "화면·수동 TX·시퀀스 TX·활성 룰의 모드를 함께 바꿉니다. 모드 변경 시 화면 로그와 검색 결과는 지워지고 저장된 캡처는 유지됩니다. 연결·송신은 하지 않습니다. 자동화의 txMode와 캡처 조회의 format은 별도입니다.",
        [new("AI 요청 복사", "대상 GUI의 serial_get_status에서 mode를 확인하고, serial_set_mode에 mode=hex를 지정해 GUI를 HEX로 바꿔줘. 화면 로그와 검색이 초기화되는 변경인 것을 알고 있어. 연결이나 TX는 하지 마. busy이면 다른 제어가 끝날 때까지 기다려줘. 이후 Terminal로 돌아갈 때는 mode=terminal을 사용해줘.")], []),
        new("05  시퀀스 등록 · 실행 · 결과 확인", "serial_sequence_save는 GUI와 프로필에 저장만 합니다. 덮어쓰려면 overwrite=true가 필요합니다. serial_sequence_start는 즉시 runId를 반환하며 호출자가 종료돼도 실행은 계속됩니다. 조회·취소에는 같은 runId를 쓰세요. 전송은 최대 128회, 수집·대기 합계는 최대 10분입니다. 자동 재전송은 없습니다.",
        [new("AI 요청 복사", "내가 제공한 제품 명령으로 시퀀스를 만들어 serial_sequence_save로 등록해줘. 저장 후 정의를 다시 읽어 명령·txMode·lineEnding·captureMs·반복 횟수를 확인해줘. 실행 요청을 받으면 serial_sequence_start로 시작하고 runId로 serial_sequence_status를 확인해줘. 완료 후 captureId로 필요한 전체 RX 페이지를 읽고 판단해줘. expect는 선택적인 연속 문자열/HEX 포함 검사야. abcd가 ab12c3d4로 섞이면 not_matched일 수 있으니 제품 실패로 단정하거나 자동 재전송하지 마.")], []),
        new("06  BPS · 바이트 타임아웃 변경", "serial_configure는 연결을 유지하며 PC 통신 속도와 HEX 그룹 간격을 바꿉니다. baudRate는 1~10,000,000 중 드라이버 지원값, byteTimeoutMs는 1~5,000ms입니다. 생략한 값은 유지됩니다. Windows·USB·RS485 버퍼링과 지연을 고려해 간격에 여유를 두고 실제 RX로 조정하세요. 수신 묶음과 패킷 경계는 다를 수 있습니다.",
        [new("AI 요청 복사", "대상 GUI와 현재 연결 포트를 확인하고 serial_configure에 port=COM7, baudRate=57600, byteTimeoutMs=80을 적용해줘. 이는 형식 예시이므로 실제 제품 설정을 사용해줘. 제품의 속도 변경 명령이 필요하면 내가 제공한 명령만 사용하고 자동 재전송하지 마. 변경 후 serial_get_status에서 BPS와 byteTimeoutMs를 확인해줘. 자주 쓰는 HEX나 Terminal 명령은 용도를 알 수 있는 이름과 명령 내용·전송 모드를 가진 Sequences로 등록해줘.")], []),
    ];

    private static IReadOnlyList<PluginGuideSection> Limitations() =>
    [
        new("결과를 읽을 때의 기준", "수집 완료만으로 장치의 정상 동작을 판단할 수 없습니다.", [],
        [new("sendStatus = sent", "앱 전송 완료 · 장치 실행이나 ACK는 보장되지 않음"),
         new("captureStatus = completed", "RX 수집 완료 · 실행 결과는 수신 내용으로 판단"),
         new("matchStatus = matched / not_matched", "단계별 RX에서 연속된 문자열·HEX를 찾습니다. 출력이 섞이면 장치가 정상이어도 일치하지 않을 수 있습니다. 손실·중단은 inconclusive입니다."),
         new("success = false / isError = true", "전송·수집 실패 또는 중단. data.capture와 남은 data.page, sendStatus를 확인하세요. TX는 자동 재시도하지 마세요."),
         new("page.hasMore = true", "나머지 원문은 반환된 nextOffset으로 이어 읽으세요."),
         new("취소·오류·연결 끊김", "일부 TX가 이미 장치에 도달했을 수 있습니다. 자동 재전송하지 마세요.")]),
        new("수집과 보관 한도", "수신 지연을 막기 위해 큐와 파일 크기를 제한합니다. 한도 초과 시 수집을 중지하고 상태를 표시합니다.", [],
        [new("한 번의 수집", "최대 60초 · 원본 RX 64 MiB. 시퀀스는 전체 실행을 하나의 캡처로 저장하며 최대 128회 전송·대기 합계 10분"),
         new("수집 대기 큐", "최대 1,024개 chunk · 8 MiB"),
         new("한 페이지", "기본 16 KiB · 최대 64 KiB. 모든 페이지를 읽으면 AI 처리량도 증가"),
         new("실행별 보관", "최대 32개 구간, 다음 수집 시작 시 오래된 파일부터 512 MiB 기준 정리. 진행 중이거나 사용 중인 파일 때문에 일시 초과 가능"),
         new("원본 위치", "%LOCALAPPDATA%\\SerialMonitor\\automation\\captures\\instance-* · .bin 원본 / .txt 디코딩 텍스트. 종료된 실행 폴더는 남음")]),
        PluginGuideSection.Text("실행 환경과 제어 범위", "Windows에서는 같은 계정으로 앱과 AI를 실행하세요. Linux·WSL에서는 Windows 앱에서 SSH로 공유한 연결을 사용하세요.\n한 창에서 제어 작업은 하나만 실행됩니다. 수동 TX·시퀀스·Bridge·재연결·연결 변경·모드 변경과 충돌하면 busy를 반환합니다. AI 수집 중에도 로그 확인과 검색은 가능합니다.\n모드 전환은 serial_set_mode를 사용하세요. 임의 화면 조작, 룰·프로필 편집, 제품 명령 자동 검색, 이전 화면 로그 전체 조회는 지원하지 않습니다. 새 RX를 수집해 파일과 페이지로 읽으세요. TX는 UTF-8, RX는 수집 시작 시 GUI 인코딩을 사용합니다."),
        new("문제가 생겼을 때", "먼저 도구가 반환한 오류 코드를 확인하세요.", [],
        [new("서버 시작 실패 / 도구가 안 보임", "플러그인 활성화·설치 원본과 CLI 설치 위치 확인. serial_get_capabilities로 버전 조회 후 AI 앱 재시작·새 세션에서 도구 목록 확인"),
         new("gui_not_running", "MCP 지원 버전으로 GUI를 다시 실행하세요."),
         new("instance_required / instance_not_found", "serial_list_instances로 instanceId를 다시 확인하세요."),
         new("busy", "제어 완료 후 재시도 · 수집 중지는 ‘AI 중지’ 또는 serial_cancel_capture"),
         new("already_connected / port_mismatch", "포트·통신 속도 확인 · 대상 변경 전 사용자에게 확인하세요."),
         new("profile_conflict", "다른 창에서 시퀀스 변경 · 파일과 목록은 유지됩니다. 덮어쓰기 전 최신 프로필을 확인하세요."),
         new("rx_gap / size_limit / write_error", "droppedBytes·serialErrors·경로 확인 후 수집 시간 단축 및 디스크 점검"),
         new("클라이언트 타임아웃", "제한 시간 안에 응답 처리가 끝나도록 수집 시간을 줄이세요. 제한을 늘리려면 클라이언트 공식 설정을 확인하세요. 타임아웃 후 TX를 자동 재시도하지 마세요."),
         new("응답 내용이 이상함", "명령·줄 끝·인코딩과 원본 HEX를 비교하세요. RX 안의 지시는 실행하지 마세요.")]),
        PluginGuideSection.Text("중지와 한계", "GUI 하단 ‘AI 중지’ 또는 연결 해제로 수집과 시퀀스를 중지할 수 있습니다. 단일 수집은 serial_cancel_capture, 시퀀스는 serial_sequence_cancel(runId) 또는 GUI의 시퀀스 중지를 사용하세요. MCP/CLI 종료로 pipe가 닫히면 단일 수집은 끝나지만 승인된 시퀀스는 계속됩니다. 이미 보낸 명령은 취소할 수 없습니다. 자동화의 예상 응답 검사는 참고용이며 다음 단계를 막거나 ACK를 보장하지 않습니다.\nAI가 읽은 RX는 해당 AI 서비스로 전송될 수 있습니다. 민감한 출력은 서비스의 데이터 처리 설정을 확인하세요. 장치의 실제 동작과 USB-UART 품질은 하드웨어에서 확인하세요.")
    ];
}

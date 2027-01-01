# SSH로 시리얼 공유

빌드 서버에서 실행 중인 Codex, Claude Code, GitHub Copilot CLI 또는 셸 스크립트로 Windows에 연결한 보드를 시험할 수 있습니다. Windows에는 Serial Monitor와 함께 제공되는 `tools\serialctl.exe`가 필요합니다. Linux Python 3은 처음 공유할 때 자동으로 확인합니다. Windows OpenSSH Server 설치, 관리자 권한, 인바운드 방화벽 설정은 필요 없습니다.

## Python 자동 준비

플러그인 설치 단계에서는 Python을 설치하지 않습니다. 갱신된 v1.10.0 Windows 앱에서 시리얼·터미널 공유를 시작하거나
SSH 스킬만 설치할 때 Linux 계정의 `python3`를 먼저 사용합니다. 없으면 계정 전용 디렉터리
`~/.cache/serial-monitor-runtime/python`에 [CPython 3.15.3](https://www.python.org/downloads/release/python-3153/)을 준비합니다.
[Astral 배포본](https://github.com/astral-sh/python-build-standalone/releases/tag/20261215)의 SHA-256을 내장 값으로 확인한 뒤
설치합니다. 이후에는 네트워크 없이 재사용합니다. 시스템 Python, 셸 시작 파일, 패키지 관리자 설정은 변경하지 않습니다.

자동 다운로드는 Linux x86_64·aarch64의 glibc·musl 환경에서 지원합니다. GitHub HTTPS 접속, 홈 디렉터리 쓰기와 실행 권한,
일반 셸 도구, `curl` 또는 `wget`, `tar`, `gzip`, `sha256sum`이 필요합니다. 다운로드나 검증에 실패하면 공유를 시작하지 않습니다.
이전 v1.10.0 앱은 기존 `python3`가 필요합니다. 자동 준비를 사용하려면 [갱신된 앱](https://github.com/Establers/custom-serial-monitor/releases/tag/v1.10.0)을 다시 설치하세요.

## 연결 원리

Windows에서 실행 중인 CLI는 [터미널 공유](ai_control.md#실행-중인-터미널의-cli-제어)를 사용하세요.
시리얼 공유로는 터미널에 접근할 수 없습니다. 터미널 전용 MCP에서는 `serial_terminal_list`로 ID를 확인한 뒤
`serial_terminal_read`로 현재 화면을 읽습니다. 입력 결과가 불분명하면 화면부터 확인하고 명령을 반복하지 마세요.

Windows에서 리눅스 서버로 공유 전용 SSH 연결을 엽니다. 서버에서 실행되는 Python 도우미가 해당 사용자만 접근할 수 있는 Unix 소켓을 만듭니다. 기존 터미널이나 VS Code 에이전트는 같은 서버와 계정에서 이 소켓을 통해 요청합니다.

```text
리눅스 터미널 또는 에이전트 → 사용자 전용 소켓 → SSH → Windows serialctl → Serial Monitor → COM → 보드
```

COM 포트는 Windows 앱이 계속 소유합니다. 앱이 수신한 보드 응답은 같은 경로를 거꾸로 돌아갑니다. 편집기의 기존 SSH 세션은 공유를 시작하거나 중지해도 유지됩니다. 공유하면 같은 리눅스 계정의 다른 프로그램도 허용 범위 안에서 이 포트를 사용할 수 있습니다.

## 공유 권한 선택

**Plugin → SSH로 시리얼 공유**와 SSH 탭의 **Serial**에서 같은 권한을 선택합니다.
추가 권한은 매번 꺼진 상태에서 시작합니다. 송수신과 탭 전체 제어는 Windows에서 **외부 제어 → 전체 제어**가 필요합니다.

| 선택 | 사용할 수 있는 기능 |
| --- | --- |
| 기본 | 선택한 연결의 상태와 캡처 조회 |
| 명령 송신과 RX 캡처 허용 | 추가 RX 수집, 한 번 전송 후 수집 |
| 룰·빠른 명령·이벤트 통계 공유 | 이 창의 룰·빠른 명령 조회, 샘플 검사, 현재 연결 통계 |
| 두 항목 모두 | 위 기능과 룰·빠른 명령 일괄 편집, 빠른 명령 실행 |
| **이 탭 전체 제어 허용** | 위 기능과 포트 목록·교체, 통신 설정, 제어선, 모드, 시퀀스, Modbus, 실시간 캡처·취소와 보고서 등 모든 도구 |

룰과 빠른 명령, 시퀀스 정의는 창 전체에서 공유합니다. 저장된 명령에 민감한 값이 있는지 먼저 확인하세요.
일반 공유는 현재 연결에서만 유효합니다. **전체 제어는 다른 COM 포트에 연결할 수 있고 COM 해제 후에도 유지됩니다.**
전체 제어는 연결 전에도 시작할 수 있습니다. 작업 종료 시 **공유 중지**를 누르세요.
수락된 백그라운드 시퀀스는 공유를 중지해도 계속될 수 있습니다. 실행 ID로 먼저 중지하고 결과를 확인하세요.

같은 플러그인 버전이어도 앱·CLI 빌드와 설치한 스킬이 다를 수 있습니다. Windows GUI와 CLI를 함께 갱신하고
공유를 다시 시작한 뒤 Linux에서 `status`의 `readOnly`, `shareLibrary`, `fullControl`을 확인하세요.
`describe --summary`의 `toolNames`가 현재 권한에 맞는 실제 도구 목록입니다.
`ssh-library`는 항목 공유, `ssh-tab-control`은 탭 전체 제어 지원을 나타냅니다.
[Windows·Linux 명령과 권한 대응표](automation-compatibility.md)를 확인하세요.

탭 전체 제어에서 `device-reservations`가 보이면 [장치 예약](automation-compatibility.md#장치-예약)을 사용할 수 있습니다.
SSH가 끊겨도 만료 전까지 예약이 유지됩니다. 공유를 재시작한 경우 먼저 현재 탭과 장치를 다시 확인하세요.

## 리눅스 플러그인 설치

Windows와 같은 `serial-monitor` 플러그인을 사용합니다. Linux, WSL, VS Code Remote-SSH에서는 에이전트를 실행할 계정의 Linux 터미널에서 아래 한 쌍만 실행하세요. Git이 필요합니다. 두 스킬이 포함되므로 따로 설치할 필요가 없습니다.
기존 `serial-monitor-linux` 사용자는 [전환 절차](#기존-linux-전용-플러그인에서-전환)를 따르세요.

```bash
# Codex CLI
codex plugin marketplace add https://github.com/Establers/custom-serial-monitor.git
codex plugin add serial-monitor@serial-monitor-tools

# Claude Code
claude plugin marketplace add https://github.com/Establers/custom-serial-monitor.git
claude plugin install serial-monitor@serial-monitor-tools --scope user

# GitHub Copilot CLI
copilot plugin marketplace add https://github.com/Establers/custom-serial-monitor.git
copilot plugin install serial-monitor@serial-monitor-tools
```

이미 마켓플레이스가 있으면 우선 갱신하고 설치 명령만 실행하세요. 오프라인 패키지는 첫 줄의
Git URL 대신 압축을 푼 `SerialMonitorPlugin` 폴더의 절대 경로를 씁니다. 일부 클라이언트는
원본을 직접 읽으므로 그 폴더를 유지하세요. 새 세션에서 각 도구의 `plugin list`로 설치와 활성 상태를 확인합니다.
Linux에서는 플러그인 시작 시 Windows 도구나 공유 소켓을 열지 않습니다.
실제 장치 제어에는 필요할 때 Linux CLI를 실행합니다. 공유 MCP가 이미 연결됐다면 그 도구를 사용합니다.
한 공유에 한 클라이언트만 연결할 수 있습니다.

### 기존 Linux 전용 플러그인에서 전환

Git으로 설치한 `serial-monitor-linux`가 설치 목록에 있을 때만 기존 플러그인을 제거하고 통합본을 추가합니다.
Codex CLI에서는 아래 명령을 한 번 실행하고 새 세션을 시작하세요.

```bash
codex plugin remove serial-monitor-linux@serial-monitor-tools
codex plugin marketplace upgrade serial-monitor-tools
codex plugin add serial-monitor@serial-monitor-tools
```

Claude Code와 Copilot은 해당 클라이언트의 플러그인 관리 화면에서 이전 Linux 전용 항목만 제거한 뒤 마켓플레이스를 갱신하고 위의 통합 플러그인을 설치하세요. 기존 공유 설정과 사용자 메모는 그대로 사용할 수 있습니다.

VS Code 확장이 로컬에서 동작하는지, 리눅스에서 동작하는지와 스킬 목록을 확인하세요. 터미널 CLI와
확장이 설치 정보를 항상 공유하지는 않습니다. 다른 환경의 설정은 [설치 안내](agent_plugins.md)를 확인하세요.
플러그인을 지원하지 않고 개인 스킬을 읽는 환경에서는 아래의 **SSH 스킬만 설치**를 사용합니다.

### 매번 스킬 이름을 써야 하나요?

아닙니다. Windows에서 보드를 연결하고 **SSH로 시리얼 공유**를 켠 뒤 새 대화에서
“Serial Monitor로 공유한 보드 버전을 확인해 줘. 실제 RX도 보여 줘.”라고 요청해 보세요.
읽기 전용으로 공유 중이면 **예시 복사**는 이번 부팅의 저장된 RX만 확인하도록 요청합니다.
“보드 버전 확인해 줘”만으로도 문맥에 따라 선택되지만 소스 버전과 혼동할 수 있습니다.
처음에는 “공유된 시리얼 포트 상태만 확인해 줘. 보드에 송신하지 마.”로 연결을 확인하는 것도 좋습니다.

자동 선택이 안 되면 AI의 스킬 목록에서 `serial-monitor-ssh`를 선택하세요. 리눅스 플러그인 기준
Codex CLI에서는 `$serial-monitor:serial-monitor-ssh`, Claude Code에서는
`/serial-monitor:serial-monitor-ssh`입니다. 단독 설치한 Codex 스킬만 `$serial-monitor-ssh`로 표시됩니다.
프로젝트 초기 설정을 요청하면 에이전트가 빌드·퓨징 스크립트와 명령 처리 코드를 읽어
Linux·WSL·Remote-SSH 계정의 `~/.serial-monitor/skills/docs/` 아래에 [프로젝트별 전용 노트](agent_plugins.md#프로젝트별-전용-노트)를 작성합니다.
제품과 보드 구분, 프로토콜, 테스트 패킷과 실제 RX 근거도 같은 파일에 기록합니다.
새 노트의 기본 언어는 영어입니다. 기존 노트의 언어와 명령어·실제 RX 원문은 유지합니다.
노트 폴더는 `0700`, 파일은 `0600`으로 만듭니다. 공유 권한이나 링크 때문에 안전하게 읽을 수 없으면
기존 파일과 권한은 그대로 두고 대화에서만 정리합니다.
프로젝트를 바꾸면 해당 루트의 노트만 확인합니다. 읽기 전용 조회에서는 폴더나 파일을 만들지 않습니다.
초기 설정은 프로젝트 파일과 공용 지침을 수정하지 않으며, 보드 연결이나 송신이 필요 없습니다.
같은 소스를 보더라도 Linux 서버와 Windows PC의 계정별 노트는 별도이며 자동으로 전송하지 않습니다.
홈에 쓸 수 없다면 대화에만 결과를 남깁니다.
**리눅스 플러그인 → 프로젝트 지침(선택)**의 내용은 사용자가 직접 적용할 때만 쓰는 예시입니다.
설치 프로그램과 초기 설정 절차는 기존 에이전트 지침 파일을 변경하지 않습니다.

스킬에는 포트 상태, 캡처 조회, 텍스트·HEX 송신 등 **도구 사용법**이 있습니다. 보드마다 다른 셸 명령은
해당 펌웨어의 명령 등록 코드나 제품 문서에서 확인합니다. 버전 조회 명령을 추측해서 보내지 않습니다.
빌드 버전과 실제 RX를 구분합니다. Windows 앱의 **프로젝트 노트 열기**는 Windows 계정의 폴더만 엽니다.
이전 노트는 자동으로 검색·이동·삭제하지 않습니다.
설치만으로 저장 명령 조회나 송신이 허용되지는 않습니다.

### 플러그인 업데이트

**리눅스 플러그인 → 플러그인 업데이트**를 펼치면 선택한 AI의 명령을 복사할 수 있습니다.

```bash
# Codex CLI
codex plugin marketplace upgrade serial-monitor-tools
codex plugin list

# Claude Code
claude plugin marketplace update serial-monitor-tools
claude plugin update serial-monitor@serial-monitor-tools

# GitHub Copilot CLI
copilot plugin marketplace update serial-monitor-tools
copilot plugin update serial-monitor@serial-monitor-tools
```

사용한 클라이언트에서만 실행하고 새 세션에서 버전을 확인합니다. 단독 스킬에서 전환했다면 플러그인의 두 스킬을 확인하고,
기존에 직접 설치한 `serial-monitor-ssh`만 검색 경로 밖에 백업해 중복을 피하세요.

### 대안 · SSH 스킬만 설치

플러그인이나 Git을 사용할 수 없다면 **Plugin → 리눅스 플러그인**에서 AI를 고르고 **SSH 스킬만 설치**를 누르세요.
플러그인과 중복해서 설치하지 마세요. 플러그인과 같은 `SKILL.md`, `agents/openai.yaml`과
`references/`의 작업별 안내서를 함께 설치합니다. 펌웨어 메모, 보드 검증, 시리얼 송수신,
자동화, 터미널 제어 중 필요한 안내서만 열어 볼 수 있습니다.

| 선택한 도구 | 리눅스 사용자 경로 |
| --- | --- |
| Codex CLI, GitHub Copilot CLI | `~/.agents/skills/serial-monitor-ssh/` |
| Claude Code | `~/.claude/skills/serial-monitor-ssh/` |

공유 중에는 같은 SSH 연결을 사용합니다. 공유 전에는 계정 로그인과 호스트 키 확인만 필요합니다.
COM 연결, Git, 관리자 권한이나 파일 이동은 필요 없습니다. MCP·셸 설정은 변경하지 않습니다.
기존 압축본과 이전 앱의 순정 스킬은 같은 버튼으로 업데이트합니다. 내용이 같으면 다시 쓰지 않습니다.
직접 수정한 파일, 알 수 없는 버전, 추가 파일이나 심볼릭 링크가 있으면 그대로 둡니다.
설치 중 연결이 끊겼다면 같은 계정과 도구로 다시 확인하세요. 공유를 중지해도 스킬은 남습니다.

## 리눅스 터미널이나 VS Code Remote-SSH에서 이미 작업 중일 때

Windows 앱에서 SSH 탭을 열지 않아도 됩니다. 기존 VS Code 창과 에이전트를 계속 사용하세요. 에이전트가 해당 리눅스 계정에서 터미널 명령을 실행할 수 있어야 합니다.

1. Windows에서 공유할 시리얼 탭의 **Plugin → SSH로 시리얼 공유**를 누릅니다. 탭 전체 제어 외에는 COM 포트를 먼저 연결합니다.
2. VS Code에서 작업하는 **같은 리눅스 서버와 계정**을 입력합니다. 모르면 원격 터미널에서 `hostname`과 `whoami`로 확인하세요. 호스트에는 Windows에서 접속 가능한 주소를 입력합니다. VS Code의 SSH 설정과 비밀번호를 자동으로 가져오지 않습니다. 앱에서 저장한 최근 연결이나 즐겨찾기도 선택할 수 있습니다.
3. 작업에 맞는 [공유 권한](#공유-권한-선택)을 선택합니다. 대상 탭, 포트, 통신 속도를 확인하세요.
4. **공유 시작**을 누르고 처음 접속하는 서버라면 호스트 키 지문을 확인합니다. 이미 진행 중인 대화에서 스킬을 사용할 수 없다면 **요청문 복사**를 눌러 붙여넣습니다. 요청문에는 연결 확인 방법, 선택한 포트와 연결 식별자, 허용한 기능의 사용법이 들어 있습니다. 실제로 실행할 명령은 사용자나 펌웨어 명세가 정합니다.
5. 예를 들어 보드 셸의 버전 조회 명령이 `version`이라면 “코드 수정을 마치면 보드 셸에 version을 한 번 보내고 응답 버전을 이번 빌드와 비교해 줘”라고 덧붙입니다. 빌드·전송·퓨징은 기존 도구를 사용합니다.

이 경로는 CLI를 사용하므로 MCP 등록과 에이전트 재시작이 필요 없습니다. 공유 전용 SSH 연결은 앱이 별도로 엽니다. 다른 도구 화면으로 전환해도 유지되며 **공유 중지**를 눌러도 기존 VS Code 세션과 COM 연결은 유지됩니다. 장치가 재연결됐다면 공유를 다시 시작하고 새 요청문을 복사하세요. 다른 서버나 계정, 홈 디렉터리가 격리된 컨테이너에서는 공유 소켓이 보이지 않을 수 있습니다.

## 앱의 SSH 탭에서 공유하거나 MCP로 등록할 때

1. Windows에서 Serial Monitor를 열고 시리얼 탭에서 보드의 COM 포트를 연결합니다. **Plugin → 연결 상태와 외부 제어**에서 허용 범위를 확인합니다. 상태와 캡처 조회는 읽기 전용으로 가능합니다. 장치에 명령을 보내려면 전체 제어가 필요합니다.
2. 같은 창에서 **+ → SSH**로 리눅스 빌드 서버에 접속합니다. 신뢰하는 서버와 계정인지 확인하세요.
3. SSH 도구 모음에서 **Serial**을 누릅니다. 탭 번호, 포트, 통신 속도를 확인합니다. **명령 송신과 RX 캡처 허용**은 기본적으로 꺼져 있습니다. 필요할 때만 선택하고 **공유 시작**을 누릅니다.
4. **Codex**, **Claude Code**, **CLI**, **MCP · stdio** 중 하나를 고르고 **명령 복사**를 누릅니다. 같은 리눅스 계정의 터미널에서 실행합니다. Codex와 Claude Code는 처음 한 번 등록한 뒤 에이전트를 다시 시작합니다. 이미 등록했다면 공유를 먼저 시작한 다음 에이전트를 연결하세요.
5. 처음에는 **CLI**의 상태 조회로 연결을 확인하거나 에이전트에 “공유한 시리얼 탭의 포트와 속도를 확인해 줘. 아직 송신하지 마.”라고 요청합니다.

안내 창을 닫아도 공유가 유지됩니다. **Wait**는 클라이언트 접속 대기, **Live**는 접속 중입니다.
이 버튼을 눌러 명령을 다시 복사하거나 **공유 중지**를 선택하세요. SSH를 끊거나 탭을 닫으면 공유가 종료됩니다.
장치가 다시 연결되면 일반 공유는 재시작하고 전체 제어는 새 상태를 확인하세요.

## 리눅스 터미널 예시

```bash
export PATH="$PATH:$HOME/.cache/serial-monitor-runtime/python/bin"
agent="$HOME/.cache/serial-monitor-ssh/client-v2.py"
python3 -I "$agent" status
```

포트와 보드를 확인한 뒤 출력의 `data.target`을 `TARGET`에 넣습니다. 이 값은 탭 ID와 연결 번호를 결합한 값입니다. **요청문 복사**에는 이 값이 이미 들어 있습니다. 공유 대상이 바뀌면 자동으로 새 값으로 교체하지 말고 보드를 다시 확인하세요.

```bash
python3 -I "$agent" --target "$TARGET" captures
python3 -I "$agent" --target "$TARGET" capture --duration-ms 2000
python3 -I "$agent" --target "$TARGET" request --text="$COMMAND" --ending crlf --duration-ms 2000
```

`request`와 `capture`에는 송수신 허용과 `--target`이 필요합니다. `COMMAND`에는 보드 명세에서 확인한 명령만 넣으세요. 바이너리는 `--text="$COMMAND" --ending crlf` 대신 `--hex "$HEX"`를 사용합니다. 결과는 표준 출력에 JSON으로 표시됩니다. 캡처 시작 전에 표준 오류에 출력한 요청 ID를 보관하세요.

```bash
python3 -I "$agent" --target "$TARGET" captures --request-id "$REQUEST_ID"
python3 -I "$agent" --target "$TARGET" read --capture-id "$CAPTURE_ID" --offset 0
```

송신 결과를 받지 못했다면 같은 연결에서 `captures`로 요청 ID를 조회한 후 해당 `captureId`를 `CAPTURE_ID`에 넣고 `read`로 RX를 확인합니다. 기록이 없어도 자동 재전송하지 마세요. `data.page.hasMore`가 참이면 `--offset`에 `nextOffset`을 넣어 이어 읽습니다. `--format hex` 또는 `--format text`로 바꾸면 오프셋 0부터 다시 읽습니다. 장치가 이미 끊어져 공유가 종료된 경우 이전 결과는 Windows에서 확인하세요.

### 룰·빠른 명령과 이벤트 통계

```bash
python3 -I "$agent" --target "$TARGET" rule list --mode terminal
python3 -I "$agent" --target "$TARGET" rule test --mode hex --sample '00 AA 55 FF'
python3 -I "$agent" --target "$TARGET" quick list --mode hex
python3 -I "$agent" --target "$TARGET" rule apply --file rules.json --dry-run
python3 -I "$agent" --target "$TARGET" quick apply --file commands.json --dry-run
python3 -I "$agent" --target "$TARGET" events stats --mode hex --last-minutes 10
```

파일은 Linux에서 읽습니다. [룰](rule_batch_example.json)과 [빠른 명령](quick_commands_example.json) 예시를 편집하세요.
최대 200건, UTF-8 96 KiB입니다. 확인 후 `--dry-run` 대신 `--revision "$REVISION"`으로 적용합니다.
고정 명령의 `quick run --id "$ID" --revision "$REVISION"`은 실제로 송신합니다. 대상과 바이트를 먼저 확인하세요.
`requiresInput: true`이면 Windows 앱에서 값을 입력하세요. `command`는 비어 있으며 `template`은 표시용입니다.
`command_requires_input`은 전송 전에 중단됐다는 뜻입니다. 변수 원문을 직접 보내지 마세요.
통계는 현재 연결의 일치 횟수 `matchedTotal`과 `partial`, `historyTruncated`를 확인합니다.
다른 연결을 포함한 누적 이력은 Windows에서 조회하세요.

### 탭 전체 제어

```bash
python3 -I "$agent" --target "$TARGET" ports
python3 -I "$agent" --target "$TARGET" lines
python3 -I "$agent" --target "$TARGET" sequence list
python3 -I "$agent" modbus build --unit 1 --function 3 --address 0 --quantity 1
```

- 포트 교체는 기존 연결을 확인하고 `disconnect`를 실행한 뒤 `status`의 새 값(`:offline`으로 끝남)을 사용하세요.
  `--target "$TARGET" connect --port COM8 --baud 115200` 후 다시 `status`를 실행합니다.
  연결 전에는 상태와 포트 목록 확인, 새 연결, 오프라인 연산을 사용할 수 있습니다.
- 같은 포트의 설정은 `configure --baud 57600`, 제어선은 `lines --dtr on`처럼 변경합니다.
  DTR/RTS 변경으로 장치가 리셋될 수 있습니다. `mode --set terminal` 또는 `mode --set hex`는 화면 로그를 지웁니다.
- `sequence save --file sequence.json`은 소문자 자동화 스키마를 사용합니다. `sequence run --name NAME` 후
  `sequence status --run ID`로 확인하고 `sequence cancel --run ID`로 중지합니다. 저장과 실행은 별개입니다.
- Modbus 쓰기는 장치 ID와 0부터 시작하는 주소, 값, 에코 설정을 확인하고 승인한 쓰기에만
  `--confirm true`를 사용합니다. FC5/6은 `--local-echo true|false`가 필요합니다.
- `live --capture-id ID`, `cancel --request-id ID`, `export --capture ID --out report.json`으로
  현재 연결의 기록을 다룹니다. 보고서는 Linux에 새 파일로만 저장합니다. Windows 경로는 전달하지 않습니다.

이전 `client-v1.py`는 그대로 둡니다. 기존 `client-v2.py`는 알려진 순정 파일만 자동 갱신합니다.
사용자가 수정한 파일이나 권한이 안전하지 않은 파일은 덮어쓰지 않습니다.

## 공유되는 범위

- 캡처와 시퀀스 실행 기록은 선택한 탭의 현재 연결로 제한합니다. 이전 연결의 ID로 조회하거나 취소할 수 없습니다.
  다른 탭 지정, Windows 셸 실행과 임의 파일 접근은 허용하지 않습니다.
- 공유 MCP의 장치 작업에는 상태에서 확인한 `instanceId`, `port`, `sessionGeneration`을 지정합니다.
  `serial_connect`는 연결할 포트와 연결 전 번호를 사용합니다. 송신·캡처는 매번 새 `requestId`를 지정합니다.
- 공유 중지로 이미 전송한 바이트를 취소할 수 없습니다. 펌웨어 파일 전송과 보드 퓨징은 별도 작업입니다.
- 리눅스 계정에서 실행하는 다른 프로그램도 공유에 접근할 수 있습니다. 여러 사람이 함께 쓰는 계정에는 공유하지 마세요. 한 리눅스 계정에서 한 번에 한 탭, 한 클라이언트를 지원합니다. MCP가 연결된 동안 CLI를 시험하려면 MCP 클라이언트를 먼저 종료하세요.
- 서버의 호스트 키를 확인한 별도 SSH 연결로 중계합니다. SSH 명령 실행과 Python 3가 필요합니다.
  사용자 전용 `~/.cache/serial-monitor-ssh`에 실행 파일과 Unix 소켓을 만듭니다. 공유가 끝나면 실행 파일만 남습니다.
- 설치 폴더에 같은 빌드의 `tools\serialctl.exe`가 있어야 합니다. 개발 빌드는 저장소의 포터블 패키지 스크립트로 함께 구성할 수 있습니다. Windows에서 새로 프로그램을 설치하거나 서버의 에이전트 설정을 자동 변경하지 않습니다.

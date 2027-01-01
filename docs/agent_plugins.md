# Serial Monitor Plugin 설치와 업데이트

Windows와 Linux 모두 [마켓플레이스](https://github.com/Establers/custom-serial-monitor)에서
`serial-monitor@serial-monitor-tools` 하나를 설치하세요. 두 스킬과 CLI·MCP 참고 문서를 함께 제공합니다.
기본은 CLI입니다. 플러그인은 설치 또는 시작할 때 MCP 서버를 등록하거나 실행하지 않습니다.

| 에이전트 실행 위치 | 스킬 | 연결 방식 |
| --- | --- | --- |
| Windows 로컬 | `serial-monitor-control` | PowerShell로 앱의 `serialctl.exe`를 호출합니다. 같은 Windows 계정을 사용하세요. Python은 필요 없습니다. |
| Linux, WSL, Remote-SSH | `serial-monitor-ssh` | [시리얼 공유](ssh-serial-agent.md#리눅스-플러그인-설치) 시 Linux CLI를 사용합니다. 공유 MCP가 이미 연결된 경우 그 연결을 유지하세요. |

Windows 플러그인의 진입점은 `scripts/Invoke-SerialCtl.ps1`입니다. 매번 기존 실행 경로와
`plugin-settings.json`의 읽기 전용 설정을 확인합니다. CLI 직접 실행은 별도 경로입니다.
읽기 전용이 필요하면 `serialctl --read-only status`처럼 명령 앞에 `--read-only`를 붙이세요.
새 읽기 전용 CLI를 지원하지 않는 구버전에서는 권한을 낮추지 않고 중단합니다. 앱을 업데이트하거나
아래 읽기 전용 MCP를 사용하세요. GUI의 창별 권한과 터미널 별도 승인은 그대로 적용됩니다.

읽기 전용 CLI와 Linux [Python 자동 준비](ssh-serial-agent.md#python-자동-준비)는 갱신된 v1.10.0 앱에서 지원합니다.
이전 v1.10.0을 설치했다면 [설치형 또는 포터블](https://github.com/Establers/custom-serial-monitor/releases/tag/v1.10.0)을 다시 받으세요.
앱 폴더에서 `.\tools\serialctl.exe describe --json`을 실행해 `features`에 `read-only-cli`가 있는지 확인할 수 있습니다.
Git 플러그인 업데이트만으로 설치된 앱의 SSH 동작은 바뀌지 않습니다.
이전 Linux 전용 플러그인을 사용한다면 [전환 절차](ssh-serial-agent.md#기존-linux-전용-플러그인에서-전환)를 먼저 따르세요.

## 선택 사항 MCP

기존에 직접 등록한 연결은 유지됩니다. CLI와 MCP가 같은 권한을 사용하도록 하려면
플러그인 폴더의 `scripts/Start-SerialMonitorMcp.ps1`을 사용하세요. 다음은 고정된 플러그인 폴더에서
실행하는 Codex 예시입니다. 동일한 이름의 등록이 이미 있다면 먼저 확인하세요.

```powershell
$launcher = (Resolve-Path .\scripts\Start-SerialMonitorMcp.ps1).Path
codex mcp add serial-monitor -- powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $launcher
```

읽기 전용 연결은 마지막에 `-ReadOnly`를 붙이세요. 다른 호스트에서는 [직접 MCP 등록](ai_control.md#수동-mcp-등록-호환-경로)을 확인하세요.
한 Linux 공유에는 클라이언트 하나만 연결할 수 있습니다. 공유 MCP와 CLI를 동시에 실행하지 마세요.

## Windows와 Linux 빠른 설치

AI가 실행되는 컴퓨터의 터미널에서 해당 클라이언트의 명령만 실행하세요.
Windows 로컬 제어는 Serial Monitor v1.6.0 이상이 필요합니다.

### Codex 데스크톱·CLI

```powershell
codex plugin marketplace add https://github.com/Establers/custom-serial-monitor.git
codex plugin add serial-monitor@serial-monitor-tools
```

설치 후 데스크톱 앱을 재시작하거나 CLI에서 새 세션을 시작합니다.
Codex IDE 확장은 [직접 MCP 등록](ai_control.md#수동-mcp-등록-호환-경로)을 사용하세요.

### Claude Code

```powershell
claude plugin marketplace add https://github.com/Establers/custom-serial-monitor.git
claude plugin install serial-monitor@serial-monitor-tools --scope user
```

Claude Code 확장에서는 대화의 `/plugin` 메뉴를 사용할 수 있습니다.
설치 후 `/reload-plugins` 또는 새 세션에서 사용합니다.

### GitHub Copilot CLI

```powershell
copilot plugin marketplace add https://github.com/Establers/custom-serial-monitor.git
copilot plugin install serial-monitor@serial-monitor-tools
```

설치 후 `/restart` 또는 새 세션에서 사용합니다.

### GitHub Copilot의 VS Code 환경

`chat.plugins.enabled`를 활성화한 뒤 Copilot 대화에서 각 줄을 실행합니다.

```text
/plugin marketplace add https://github.com/Establers/custom-serial-monitor.git
/plugin install serial-monitor@serial-monitor-tools
```

플러그인 관리 UI로 설치했다면 업데이트도 같은 UI에서 관리하세요.
Copilot CLI에 설치한 플러그인도 VS Code에서 확인할 수 있습니다.

## 연결 확인

새 AI 세션에 다음 요청을 붙여넣습니다.

> Serial Monitor 플러그인의 지원 기능과 열린 시리얼 탭의 이름, 포트, 연결 상태를 조회해줘.
> 탭이 여러 개면 먼저 대상 ID를 확인해줘. 장치에 명령을 보내거나 연결을 바꾸지는 마.

한 창의 각 탭은 별도 인스턴스입니다. 이름이 같으면 대상 탭의 **Plugin**에서 `instanceId`를 복사하세요.
탭을 다시 열면 새 ID를 확인합니다. 제어 권한과 저장된 시퀀스는 창에서 공유합니다.
장치에 연결하지 않아도 기능과 탭 상태를 조회할 수 있습니다. 실제 제어에는 대상 포트와 제품 명령 문서를
제공하세요. 전송 완료만으로 제품 성공을 판단하지 말고 실제 RX를 확인해야 합니다.

MCP 출력 연결이 끊기거나 stdout/stderr를 5초 동안 전달하지 못하면 플러그인은 오류로
종료하고 자식 CLI를 정리합니다. 전송은 재시도하지 않습니다. 연결 종료로 이미 보낸
명령이 취소되지는 않으며, 시작이 수락된 백그라운드 시퀀스는 GUI에서 계속 실행됩니다.

## 다른 펌웨어 프로젝트에서 자동으로 사용하기

Windows에서는 `serial-monitor-control`, Linux와 Remote-SSH에서는 `serial-monitor-ssh`를
에이전트가 실행되는 계정에 준비합니다. 새 세션에서 다음과 같이 요청할 수 있습니다.

> 처음 쓰는 펌웨어 프로젝트야. 빌드·퓨징 방법과 UART 명령을 찾아 정리해 줘. 지금은 보드에 연결하지 마.

### 프로젝트별 전용 노트

플러그인 v1.5.0부터 빌드·퓨징 절차, 제품 식별 정보, 프로토콜 분석과 테스트 기록을
**펌웨어 프로젝트마다 Markdown 한 파일**에 모읍니다. 파일은 에이전트가 실행되는 계정의 홈에 둡니다.
새 노트의 기본 언어는 영어입니다. 다른 언어를 요청할 수 있으며 기존 노트는 요청 없이 번역하지 않습니다.
명령어, 소스 기호, 프로토콜 필드와 실제 RX는 원문을 유지합니다. 대화에는 사용자의 언어로 답합니다.
대상 프로젝트에는 문서, 임시 파일, 설정, `.gitignore` 항목을 추가하지 않습니다.
기존 `AGENTS.md`, `CLAUDE.md`, `GEMINI.md`, README와 팀 문서도 그대로 둡니다.

| 에이전트 실행 위치 | 노트 저장 위치 |
|---|---|
| Windows | `%USERPROFILE%\.serial-monitor\skills\docs\` |
| Linux·WSL·Remote-SSH | `~/.serial-monitor/skills/docs/` |

Windows 앱에서 **Plugin → Windows 빠른 시작 → 프로젝트 노트 열기**를 누르면 위의 Windows 폴더가 열립니다.
폴더가 없으면 빈 폴더만 만듭니다. 파일 선택과 편집은 에이전트가 담당합니다.
이전 앱의 **메모리 열기** 버튼은 플러그인만 업데이트해도 바뀌지 않으므로 앱도 함께 업데이트하세요.

예를 들어 `sensor` 프로젝트의 노트 이름은 `sensor-7d9e1ab482c3f610.md`와 같은 형태입니다.
스킬이 펌웨어 루트의 절대 경로로 식별자를 계산하므로 폴더 이름이 같은 프로젝트도 구분됩니다.
여러 제품을 한 저장소에서 개발한다면 현재 제품의 펌웨어 폴더가 기준입니다.
같은 폴더를 가리키는 디렉터리 링크나 경로 끝의 구분자는 새 노트를 만들지 않습니다.
Windows에서 예전에 경로 끝의 `\`까지 포함해 만든 노트만 있다면 그대로 사용합니다.
두 파일이 모두 있으면 끝 구분자를 제외한 경로로 만든 노트를 사용하고 다른 파일도 보존합니다.
설치된 스킬이나 플러그인 캐시와 분리되어 있어 플러그인을 교체해도 노트가 남습니다.

1. 초기 설정이나 기록을 요청하거나 문서 정리가 허용된 실기 개발 작업에서 에이전트가 기존 문서와 빌드 설정,
   CI, 스크립트가 호출하는 파일을 읽습니다. 보드에 맞는 컴파일 조건과 UART 명령 처리 코드를 확인합니다.
   초기 설정만 요청하면 빌드·장치 연결·예약·퓨징·송신을 하지 않습니다.
2. 빌드 명령과 산출물, 퓨징 도구를 실행할 호스트와 프로브 선택 방법, UART 설정을 기록합니다.
   제품명·모델/코드·별칭, 보드와 연결 제품의 차이를 적고 이름이 비슷해도 임의로 합치지 않습니다.
   패킷 구조와 길이, 체크섬·CRC, 터미널과 HEX 명령의 줄 끝, 조회와 쓰기의 차이 및 부작용을 정리합니다.
   재사용할 테스트 패킷, 통신 조건, 기대 응답, 실제 RX와 판정을 짧은 코드·캡처 근거와 함께 남깁니다.
   소스에서 확인한 사실, 실측 결과, 추정과 미확인은 구분합니다.
   출처는 펌웨어 루트 기준 경로와 함수 이름으로 적습니다. 비밀번호, 예약 ID, 개인 경로, 현재 COM 번호,
   장치 일련번호와 원본 로그는 저장하지 않습니다.
3. 프로젝트에 관한 후속 질문이나 장치 작업, 대상 변경 시에는 읽기 전용 요청에서도
   기존 노트를 먼저 읽고 현재 소스와 대조합니다. 편집할 때는 바뀐 사실과 빠진 내용만 반영하고
   사용자 메모를 보존합니다. 변경이 없으면 다시 쓰지 않습니다. 조회·일회성 명령·리뷰·빌드만
   요청하거나 읽기 전용으로 작업하면 노트나 저장 폴더를 만들지 않습니다.

> 이 프로젝트에서 확인한 보드별 패킷 형식과 테스트 조건, 기대 응답과 실제 RX의 차이를 기존 노트에 정리해 줘. 다시 송신하지 마.

**이전 노트 보존**

기존 Windows 공용 폴더 `%LOCALAPPDATA%\SerialMonitor\Notes`와 프로젝트의 `docs/serial-monitor.md`는
그대로 둡니다. 자동으로 검색·가져오기·이동·삭제하지 않습니다. 필요한 경우 사용자가 지정한 이전 파일만
읽기 전용으로 참고합니다. 프로젝트 루트가 불명확하거나 홈 폴더를 사용할 수 없거나,
저장 위치가 프로젝트 내부이거나 노트가 링크 또는 공유 파일이면 대화에서만 정리합니다.

### 에이전트가 노트를 찾는 방식

Windows 스킬은 `Get-ProjectNotePath.ps1`, Linux 스킬은 `references/firmware-notes.md`의 Python 예제로
경로를 계산합니다. 조회 자체는 파일이나 폴더를 만들지 않습니다. 에이전트가 일반 파일 도구로 읽고 편집하므로
노트 전용 CLI·MCP나 시리얼 공유 연결이 필요 없습니다.
같은 컴퓨터에서 같은 계정과 같은 펌웨어 경로를 쓰는 에이전트는 동일한 노트를 활용할 수 있습니다.
다른 계정이나 SSH 서버, 경로를 옮긴 프로젝트, 별도 체크아웃은 각각 새 노트를 사용합니다.
노트를 다른 호스트로 자동 전송하지 않습니다. 스킬을 사용할 수 없는 에이전트에는 같은 계정에서
저장한 노트 경로를 직접 알려 줄 수 있습니다.

### 실기 작업으로 이어가기

“수신 타임아웃을 고치고 실기에서 확인해 줘”처럼 요청하면 에이전트가 노트를 참고해
빌드 후 [장치 예약](automation-compatibility.md#장치-예약)을 진행합니다. 노트는 기록이나 송신 권한을 부여하지 않습니다.
현재 보드와 허용 범위를 확인하고, 실제 RX 판정과 작업 종료 시 예약 해제는 에이전트가 담당합니다.

### 처음 한 번 확인할 사항

- GUI의 `supportedFeatures`에 `device-reservations`가 있고 CLI 또는 MCP에 `serial_reserve`,
  `serial_reservation_status`, `serial_release`가 있어야 합니다. 버전 번호만으로 판단하지 않습니다.
- Linux에서는 **이 탭 전체 제어 허용**을 별도로 선택합니다. Windows의 COM 공유만으로는
  Windows USB 프로그래머를 실행할 수 없습니다. 퓨징이 필요하면 해당 프로그래머에 접근할 수 있는
  프로젝트의 기존 명령이나 허용된 실행 경로도 준비합니다.
- 예약은 같은 저장소를 쓰는 Serial Monitor 자동화 요청 사이에서 동작합니다. 외부 퓨징 도구가
  같은 COM을 열어야 한다면 에이전트가 예약을 유지한 채 시리얼 연결만 닫고 기록 후 다시 연결합니다.
  예약 ID, 비밀번호와 개인키는 프로젝트 문서나 결과 보고서에 남기지 않습니다.

## 빠른 명령과 이벤트 통계

Linux에서는 [SSH 공유](ssh-serial-agent.md)에서 필요한 항목을 허용합니다.
**이 탭 전체 제어 허용**을 선택하면 Linux CLI와 공유 MCP로 포트·제어선·시퀀스·Modbus까지 사용할 수 있습니다.
버전 번호가 같아도 지원 범위가 다를 수 있습니다. [명령 대응표](automation-compatibility.md)와 현재 `toolNames`를 확인하세요.

Windows에서 GUI와 CLI가 `quick-commands`, `event-stats`를 지원하면 다음처럼 요청하세요.

> ‘진단’ 그룹에 터미널 status 명령을 CRLF로 등록하고 HEX 00 AA 55 FF도 별도 명령으로 등록해 줘.
> 저장만 하고 전송하지 마.

> 이 탭에서 최근 10분 동안 발생한 터미널과 HEX 이벤트를 구분해서 횟수와 평균 간격을 알려줘.
> 누락된 기록이 있는지도 확인해 줘.

[빠른 명령 사용법](ai_control.md#quick-commands)과 [이벤트 통계 필드](ai_control.md#event-stats)를 참고하세요.

## 터미널·HEX 룰 일괄 편집

Windows에서 GUI와 CLI가 모두 `log-rules`를 지원하면 플러그인에 아래처럼 요청할 수 있습니다.

> 지금 탭의 터미널 룰 중 ERROR나 WARN이 들어간 줄을 빨간색으로 강조하고 이벤트를 세어 줘.
> HEX에서는 AA 55를 청록색으로 표시해 줘. 기존 룰을 먼저 확인하고 변경 전 미리보기를 보여줘.

목록은 `serial_rule_list`, 일괄 변경은 `serial_rule_apply`를 사용합니다.
[CLI 명령과 JSON 예제](ai_control.md#log-rules)를 참고하세요. 포트 연결이나 모드 전환은 필요 없습니다.

## 업데이트

프로그램은 인스톨러로, 플러그인은 아래 명령으로 업데이트합니다.

```powershell
# Codex: 원본 갱신 후 설치 상태 확인·앱 재시작·새 세션
codex plugin marketplace upgrade serial-monitor-tools
codex plugin list

# Claude Code: 갱신 후 /reload-plugins 또는 새 세션
claude plugin marketplace update serial-monitor-tools
claude plugin update serial-monitor@serial-monitor-tools

# Copilot CLI: 갱신 후 /restart 또는 새 세션
copilot plugin marketplace update serial-monitor-tools
copilot plugin update serial-monitor@serial-monitor-tools
```

VS Code Copilot은 `/plugin update serial-monitor@serial-monitor-tools` 또는
설치에 사용한 관리 UI의 Update를 사용합니다. 마켓플레이스 목록 새로고침과 설치한
플러그인 업데이트는 도구마다 다르므로, 반영된 버전을 확인하세요.

| 변경 내용 | 사용자 작업 |
| --- | --- |
| GUI 개선·제어 기능 수정·호환되는 새 MCP 도구 | 프로그램 업데이트 후 GUI 실행·MCP 재연결 |
| AI 작업 절차·skill 변경 | 플러그인 업데이트 후 재로드·새 세션 |
| 버전 호환 오류 | 안내된 프로그램 또는 플러그인을 업데이트 |

프로그램과 플러그인의 버전 번호는 같을 필요가 없습니다. 현재 플러그인은 **v1.5.0**입니다. Windows 로컬 제어는
CLI v1.6.0 이상과 제어 API 1.x를 사용합니다. 탭 정보 조회와 상속 설정 보호는 CLI와 GUI에서
`serial-tabs`, `sequence-inheritance-guard` 지원을 확인하세요. CLI·MCP 입력 검증, 취소·종료,
포화 상태의 취소 경로, 원래 연결 세션에 묶인 TX, 캡처 페이지와 다중 바이트 문자
경계를 지키는 시퀀스 기대값 검사는 **프로그램 v1.6.2**에 포함됩니다. 최소 호환 버전을
충족해도 수정사항까지 설치된 것은 아니므로 GUI와 CLI를 함께 v1.6.2 이상으로
업데이트하세요. `serial_get_capabilities` 또는
`serialctl describe --json`으로 CLI의 버전·지원 기능을 확인할 수 있습니다.
실행 중인 구버전 GUI는 새 GUI로 다시 실행하세요.

프로그램 설치 전에 진행 중인 수집·시퀀스를 마치고 GUI와 MCP 연결을 종료합니다.
설치 후 GUI를 실행하고 MCP를 다시 연결하세요.

단독 skill을 사용한다면 프로그램 업데이트만으로 바뀌지 않습니다. 새
`SerialMonitorSkills.zip`의 설치 스크립트를 기존과 같은 클라이언트·범위·경로로
다시 실행하세요. `serial-monitor.local.json`이나 수동 MCP의 실행 경로가 예전
`artifacts`/빌드/설치 폴더를 가리키는지도 확인합니다. 새 MCP 연결에서
`serial_get_capabilities`의 `data.cliVersion`을 확인한 뒤 `serial_list_instances`와
`serial_get_status`로 사용할 GUI를 조회하세요. CLI의 버전 조회만으로 실행 중인
GUI까지 새 버전으로 바뀌지는 않습니다. 연결 점검에 TX는 필요하지 않습니다.

개발 중에는 같은 v1.6.2 표기 안에서도 코드가 계속 바뀔 수 있습니다. 구현과 리뷰가
끝난 소스를 기준으로 GUI·CLI·플러그인·단독 skill 배포본을 함께 다시 만들고 검증하세요.
앞서 만든 설치 파일·ZIP은 이후 수정사항을 자동으로 포함하지 않습니다. 실행 중인
장치 작업 때문에 설치를 미뤘다면 스킬 내용만 갱신하고, 프로그램 교체·MCP 재연결은
그 작업을 마친 뒤 적용합니다. GUI와 CLI를 모두 갱신해야 일반 연결 포화 시의
취소 전용 경로와 세션 변경 보호를 함께 사용할 수 있습니다.

새 플러그인에서 [RX Check](automation-rx-check.md)와 [Modbus RTU](automation-modbus.md)를 사용하려면
GUI와 CLI도 해당 기능이 있는 빌드로 맞추세요. 자세한 [명령 예제와 진단](ai_control.md)을 확인하세요.

## 버전 진단과 실행 경로 고정

MCP에서 `serial_doctor`를 호출하세요. 해당 도구가 없는 구버전 CLI도 플러그인 1.1.0 이상의
런처에서 아래 명령으로 확인할 수 있습니다. 플러그인 폴더에서 실행하세요.

```powershell
powershell.exe -NoProfile -File .\scripts\Start-SerialMonitorMcp.ps1 -Mode doctor
```

`resolution`은 CLI를 선택한 방법이며 `cliPath`는 실제 경로입니다. 런처 진단은 GUI에 접속하지 않습니다.
누락 기능과 `updateRecommended`를 확인하세요. `skillVersion`은 플러그인에 포함된 파일 기준입니다.
런처의 `cliToolCount`는 CLI가 제공하는 전체 도구 수입니다. 읽기 전용 설정을 적용한 뒤
서버가 제공하는 도구 수는 MCP `serial_doctor`의 `toolCount`에서 확인하세요.
호스트가 모델에 전달할 때 도구나 스킬 본문 일부가
빠질 수 있습니다. `serial_get_capabilities`가 `summary`를 지원하면 `{"summary":true}`로
`toolNames`를 받아 에이전트에 보이는 도구와 비교하세요. 누락된 경우 짧은 도구 설명을
포함한 CLI와 플러그인 1.1.1 이상을 함께 사용하고 새 세션에서 확인하세요.
시퀀스 시작 전에 `serial_sequence_status`와 `serial_sequence_cancel`이 보이는지 확인하세요.
단독 스킬은 기존 설치 위치에서 별도로 업데이트하세요.

환경변수가 전달되지 않는 호스트에서는 `%LOCALAPPDATA%\SerialMonitor\automation\plugin-settings.json`에
사용할 옵션만 지정하고 호스트를 재시작합니다. 아래 예시는 읽기 전용입니다.

```json
{"cliPath":"D:\\Apps\\SerialMonitor\\tools\\serialctl.exe","readOnly":true}
```

두 항목은 선택 사항입니다. 런처의 `-CliPath`, 전달된 `SERIAL_MONITOR_CLI`, 이 파일의 `cliPath`,
기본 탐색 순으로 적용됩니다. `readOnly: true`는 이 사용자의 새 플러그인 연결에 적용됩니다.
읽기 전용을 지원하지 않는 CLI에서는 연결을 거부합니다. 별도 서버를 시작할 때는
`serialctl mcp --read-only` 또는 런처의 `-ReadOnly`를 사용할 수 있습니다.

## 실행 파일을 찾지 못할 때

플러그인은 가까운 프로그램 폴더, 실행 중인 GUI, 설치 기록과 기본 경로 등에서
`serialctl.exe`를 찾습니다. 여러 위치의 프로그램이 실행 중이거나 포터블 경로를
명시해야 한다면 `SERIAL_MONITOR_CLI`를 설정하고, AI 호스트가 이 변수를
플러그인의 stdio MCP 프로세스에 전달하는지 확인하세요.

```powershell
$env:SERIAL_MONITOR_CLI = 'D:\Apps\SerialMonitor\tools\serialctl.exe'
# 사용하는 AI 호스트를 같은 창에서 시작
```

이 설정은 현재 PowerShell에서 시작하는 자식 프로세스에 적용됩니다. 이미 실행 중인
데스크톱 앱에는 전달되지 않으므로 호스트의 환경 설정을 적용하고 앱을 다시 실행하세요.

호스트가 MCP의 환경 변수를 필터링하면 앱을 재시작해도 위 변수만으로는 경로를
지정할 수 없습니다. Codex CLI 0.164.0-alpha.11.1에서 이 제한을 확인했습니다.
이 경우 호환되는 프로그램을 설치해 자동 탐색을 사용하거나,
[직접 MCP 등록](ai_control.md#수동-mcp-등록-호환-경로)으로 실행 파일의 절대 경로를
지정하세요. 플러그인 캐시의 파일을 직접 수정하면 업데이트 시 사라질 수 있습니다.

## 기존 skill·MCP에서 전환

플러그인을 설치하고 읽기 전용 연결 테스트를 마친 뒤, 대체한 기존 skill·수동 MCP 등록만
해당 AI 도구에서 비활성화하거나 제거합니다. 개인 수정본은 보존하세요.
플러그인 설치가 기존 설정을 자동으로 삭제하지는 않습니다.
플러그인을 지원하지 않는 환경은 [단독 skill](https://github.com/Establers/custom-serial-monitor/blob/main/docs/agent_skills.md)이나
[직접 MCP 등록](ai_control.md#수동-mcp-등록-호환-경로)을 유지할 수 있습니다.

<a id="share"></a>

## 공유·개발·오프라인 설치

다른 사람에게는 프로그램 다운로드 경로와 이 가이드를 전달합니다.
Git 설치 명령은 플러그인 파일이 저장소의 배포 브랜치에 게시된 뒤 사용할 수 있습니다.

오프라인·게시 전 개발본은 `<프로그램 폴더>\agent-plugin` 또는
`SerialMonitorPlugin.zip`을 푼 `SerialMonitorPlugin` 폴더를 사용할 수 있습니다.
해당 도구의 `plugin marketplace add` 뒤에 GitHub 주소 대신 로컬 원본 경로를 지정합니다.
같은 마켓플레이스 이름으로 Git·로컬 원본을 동시에 등록하지 않습니다.
로컬 원본은 파일 교체 후 호스트의 재로드·재시작으로 반영합니다.

배포 파일은 다음 명령으로 준비·검증합니다.

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\package_agent_plugin.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\test_agent_plugin.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\check_release_payload.ps1 -PortableDirectory release\SerialMonitorPortable
```

원본 skill은 `skills/serial-monitor-control`이며 패키징이
`plugins/serial-monitor/skills/serial-monitor-control`에 동기화합니다. Git 배포에는
생성된 skill과 manifest·마켓플레이스 목록을 함께 반영하고 새 플러그인 버전을 사용하세요.
Codex 원본에는 `.agents/plugins/marketplace.json`, Claude Code·Copilot 호환 원본에는
`.claude-plugin/marketplace.json`을 함께 제공합니다. ZIP·프로그램 번들에도 둘 다
포함됩니다. 설치 파일 생성 전 검증은 GUI·CLI·인스톨러 버전과 실제 번들의
플러그인 파일·CLI 호환성을 검사하며, `-SkipPublish`에서도 오래된 번들을 거부합니다.
이 검사는 버전과 패키지 사본의 일치를 확인합니다. 같은 버전 안의 C# 코드 변경은
최종 소스 확정 후 프로그램을 새로 빌드·publish하여 반영해야 합니다.
패키지 생성만으로 GitHub 릴리스나 공개 디렉터리에 게시되지는 않습니다.
클라이언트별 검증은 [수동 체크리스트](https://github.com/Establers/custom-serial-monitor/blob/main/docs/manual_test_checklist.md)를 참고하세요.

공식 문서: [Codex](https://developers.openai.com/plugins/build/plugins),
[Claude Code](https://code.claude.com/docs/en/discover-plugins),
[Copilot CLI](https://docs.github.com/en/copilot/reference/copilot-cli-reference/cli-plugin-reference),
[VS Code](https://code.visualstudio.com/docs/agent-customization/agent-plugins).

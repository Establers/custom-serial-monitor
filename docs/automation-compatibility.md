# Windows와 Linux 자동화 지원표

기본은 CLI입니다. Windows의 `serialctl --read-only`와 `serialctl mcp --read-only`는 아래 읽기 전용 열의 같은 작업만 허용합니다.
Linux에 시스템 Python이 없으면 [자동 준비](ssh-serial-agent.md#python-자동-준비)된 `$HOME/.cache/serial-monitor-runtime/python/bin`을 해당 셸의 PATH 끝에 추가합니다.
Windows에서는 `serialctl` 뒤에, Linux에서는 `python3 -I "$HOME/.cache/serial-monitor-ssh/client-v2.py"` 뒤에
아래 명령을 붙입니다. 명령 열에는 대표 문법을 표시했습니다. 실제 인자는 `--help`와 MCP 입력 스키마를 확인하세요.
Linux에서는 먼저 `status`로 탭·포트·연결 번호를 확인한 후 명령 앞에 `--target "$TARGET"`을 붙입니다.
포트 교체와 재연결 뒤에는 새 상태를 확인해야 합니다.

- **읽기 전용** 열의 O는 Windows MCP에서 `--read-only`로 사용할 수 있는 도구입니다.
- **SSH 최소 권한**은 기본 조회, 송수신 허용, 항목 공유, 항목 공유와 송수신 허용, 탭 전체 제어로 구분합니다.
  항목 공유는 **룰·빠른 명령·이벤트 통계 공유**를 뜻합니다. 추가 옵션은 기본으로 꺼져 있습니다.
- **탭 전체 제어**는 다른 COM 포트로 연결할 수 있고 모든 시리얼 도구를 제공합니다. GUI의 전체 제어 권한과
  공유 창의 명시적 허용이 모두 필요합니다. 다른 탭을 지정할 수 없습니다. 공유 중지 전까지 COM을 끊어도 유지됩니다.
- Linux CLI는 파일을 Linux에서 읽고 씁니다. Windows 경로를 전달하지 않습니다.
  실행·취소·오류 복구는 [SSH 공유 안내](ssh-serial-agent.md)와 [명령 안내](ai_control.md)를 참고하세요.

| MCP 도구 | Windows CLI | Linux CLI | 읽기 전용 | SSH 최소 권한 |
|---|---|---|---|---|
| `serial_terminal_list` | `terminal list` | `terminal list` | O | 터미널 전용 |
| `serial_terminal_read` | `terminal read` | `terminal read` | O | 터미널 전용 |
| `serial_terminal_input` | `terminal input` | `terminal input` | X | 터미널 전용 |
| `serial_get_capabilities` | `describe` | `describe` | O | 기본 |
| `serial_doctor` | `doctor` | `doctor` | O | 기본 |
| `serial_list_instances` | `instances` | `instances` | O | 기본 |
| `serial_get_status` | `status` | `status` | O | 기본 |
| `serial_list_captures` | `captures` | `captures` | O | 기본 |
| `serial_read_capture` | `read --capture` | `read --capture-id` | O | 기본 |
| `serial_capture_rx` | `capture` | `capture` | X | 송수신 |
| `serial_send_and_capture` | `request` | `request` | X | 송수신 |
| `serial_list_commands` | `quick list` | `quick list` | O | 항목 |
| `serial_rule_list` | `rule list` | `rule list` | O | 항목 |
| `serial_event_stats` | `events stats` | `events stats` | O | 항목 |
| `serial_rule_apply` | `rule apply` | `rule apply` | X | 항목+송수신 |
| `serial_command_apply` | `quick apply` | `quick apply` | X | 항목+송수신 |
| `serial_command_run` | `quick run` | `quick run` | X | 항목+송수신 |
| `serial_reserve` | `reserve` | `reserve` | X | 전체 |
| `serial_reservation_status` | `reservation` | `reservation` | O | 전체 |
| `serial_release` | `release` | `release` | X | 전체 |
| `serial_list_ports` | `ports` | `ports` | O | 전체 |
| `serial_connect` | `connect` | `connect` | X | 전체 |
| `serial_disconnect` | `disconnect` | `disconnect` | X | 전체 |
| `serial_configure` | `configure` | `configure` | X | 전체 |
| `serial_get_control_lines` | `lines` | `lines` | O | 전체 |
| `serial_set_control_line` | `lines --dtr` | `lines --dtr` | X | 전체 |
| `serial_set_mode` | `mode --set` | `mode --set` | X | 전체 |
| `serial_send` | `send` | `send` | X | 전체 |
| `serial_read_live` | `live --capture` | `live --capture-id` | O | 전체 |
| `serial_cancel_capture` | `cancel` | `cancel` | X | 전체 |
| `serial_export_report` | `export` | `export` | O | 전체 |
| `serial_sequence_list` | `sequence list` | `sequence list` | O | 전체 |
| `serial_sequence_get` | `sequence get` | `sequence get` | O | 전체 |
| `serial_sequence_save` | `sequence save` | `sequence save` | X | 전체 |
| `serial_sequence_delete` | `sequence delete` | `sequence delete` | X | 전체 |
| `serial_sequence_start` | `sequence run` | `sequence run` | X | 전체 |
| `serial_sequence_status` | `sequence status` | `sequence status` | O | 전체 |
| `serial_sequence_cancel` | `sequence cancel` | `sequence cancel` | X | 전체 |
| `serial_modbus_build` | `modbus build` | `modbus build` | O | 전체 |
| `serial_modbus_decode` | `modbus decode` | `modbus decode` | O | 전체 |
| `serial_modbus_read` | `modbus read` | `modbus read` | X | 전체 |
| `serial_modbus_write` | `modbus write` | `modbus write` | X | 전체 |

[터미널 제어](ai_control.md#실행-중인-터미널의-cli-제어)는 플러그인 권한을 직접 허용한 후 사용할 수 있다.
**터미널 전용** 행은 별도로 선택한 SSH 계정에서 `python3 -I "$HOME/.cache/serial-monitor-terminal/client-v2.py"`
뒤에 명령을 붙인다. 해당 터미널만 대상으로 하며 `--target` 대신 전용 목록의 `--terminal ID`를 사용한다.
로컬과 SSH는 서로 다른 ID를 발급한다. 시리얼 공유 MCP는 전체 제어에서도 터미널 도구를 열거하거나 실행할 수 없다.
터미널 전용 MCP는 터미널 도구와 기능 조회만 지원한다. 매번 묻기는 화면 읽기·입력 각각 승인이 필요하다.
읽기 전용은 입력을 거부한다. `scripts/test_tabs_native.ps1 -AppPath <빌드한 EXE> -TerminalControl`로
로컬 권한을 검사하고 `python -B scripts/test_ssh_terminal.py <빌드한 EXE>`로 임시 SSH 서버와 WSL에서 실제 CLI·MCP를 검사한다.
권한을 바꾸면 기존 ID가 폐기된다. 승인 대기 중 바뀐 화면은 전송하지 않는다. 터미널 전용 MCP의 초기 안내와
기능 조회에는 시리얼 캡처 복구 명령이 없어야 한다. 읽기 전용 MCP는 입력 도구를 안내하거나 노출하지 않는다.

실제 대화형 프로그램 검사는 별도의 빌드 작업 공간에서 `python -B scripts/test_terminal_programs.py <빌드한 EXE>`로 실행한다.
Windows PATH에 Codex CLI, Python, Node.js, PowerShell 7, Git for Windows(Bash와 Vim 포함)가 필요하다.
임시 폴더에서 Codex CLI를 `--no-daemon`으로 실행하고 로컬 HTTP 서버가 고정 응답을 보낸다. 로그인이나 외부 모델은 검사하지 않는다.
키 입력과 화면 갱신, 한글, 탭 전환, 크기 변경, 종료 후 프롬프트 복귀, Vim 파일 저장을 확인한다.

룰 목록과 이벤트 통계 응답은 두 CLI와 MCP에서 같은 출처를 표시한다.
`direction=rx`인 룰의 `rxSource`가 `device`이면 장치 전용, `external`이면 외부 프로그램 전용이다.
이 필드가 없는 RX 룰은 두 입력을 모두 검사한다. 앱에서 지정한 출처를 유지하려면
`rule update`에서 `--direction`을 생략한다. 출처 필드는 조회용이며 사용 권한은 기존과 같다.

## 프로젝트 노트와 자동화 권한

두 스킬은 [프로젝트별 전용 노트](agent_plugins.md#프로젝트별-전용-노트)를 에이전트 호스트의 파일 도구로만 다룹니다.
노트 조회·작성은 위 CLI·MCP 명령이나 SSH 공유 기능에 포함되지 않습니다. 공유를 시작하거나
탭 전체 제어를 허용해도 다른 호스트의 노트에 접근할 수 없습니다. 노트를 읽어도 TX나 퓨징 권한은 생기지 않습니다.

## 장치 예약

개발 에이전트는 먼저 빌드한 뒤, 장치가 필요한 단계부터 예약합니다. 보드 기록 도구와
로그 포트의 대상이 같은 보드인지 확인하고, 퓨징 후 탭·포트·연결 번호와 실제 부팅 응답을 다시
확인합니다. 결과 판정과 이전 빌드 비교는 호출자가 담당합니다.

1. Windows는 `--instance`로 탭을 고정합니다. Linux는 탭 전체 제어를 허용하고 명령 앞에
   `--target "$TARGET"`을 붙입니다. 전체 제어 MCP는 세 도구 모두 현재 `instanceId`, `port`,
   `sessionGeneration`을 요구합니다. 연결 전에도 예약할 수 있습니다.
2. `reserve --port COM7 --ttl-seconds 120 --wait-ms 5000`으로 예약합니다. 필수인 기본 포트에
   `--also COM8,COM9`로 최대 7개를 더 묶을 수 있습니다. 하나라도 사용 중이면 새 예약은 생기지 않습니다.
   대기는 0~60000ms, 기본 0입니다. 대기 후에도 장치 상태를 다시 확인합니다.
3. 반환한 `data.reservationId`를 작업별로 보관합니다. 터미널·HEX 송신, 수신 캡처, 연결·설정 변경,
   룰·빠른 명령 변경, 시퀀스 시작·변경, 취소에 `--reservation-id ID`를 전달합니다. MCP에서는
   `reservationId`를 최상위 인자에 넣습니다. 각 전송의 `requestId`와 별개입니다. 상태와 기록 조회에는
   ID가 필요 없습니다. `reservation --port COM7`은 예약 여부와 만료 시각을 보여 줍니다.
4. 만료 전 `reserve --port COM7 --reservation-id ID --ttl-seconds 120`으로 원래 묶음을 연장합니다.
   유효 기간은 1~3600초, 기본 120초입니다. 원래 탭에서 작업이 끝나면 `release --port COM7 --reservation-id ID`로
   해제합니다. 실행 중 해제는 `busy`입니다. 클라이언트가 사라지면 만료 후 자동으로 사용할 수 있습니다.
   진행 중인 캡처와 시퀀스는 종료까지 보호합니다. 오래된 ID로 자동 재전송하지 않습니다.

예약은 같은 Windows 사용자와 같은 저장소를 쓰는 새 버전의 자동화 요청끼리 조정합니다.
실제 COM 핸들을 열거나 닫지 않으며, 수동 조작·외부 퓨징 프로그램·직접 포트를 여는 다른 프로그램은
통제하지 않습니다. 그런 도구도 예약한 개발 에이전트가 순서를 조정해야 합니다. 장치 ID는
자동으로 판별하지 않으므로 포트 번호를 재사용한 다른 보드에 주의합니다.

강제 종료 후 사용 표시 파일이 남아도 잠금이 풀린 빈 파일만 다음 작업에서 재사용합니다.
아직 열려 있는 파일이나 만료되지 않은 예약은 유지됩니다. 표시 파일을 직접 지우지 마세요.

### 펌웨어 개발 흐름을 실기에서 확인할 때

1. Windows와 SSH Linux에서 서로 다른 에이전트 세션을 사용합니다. 자동 선택을 검증하려면
   스킬 이름과 예약 순서는 프롬프트에서 생략합니다. 승인된 보드, 허용한 기록 횟수, 사용할 수 있는
   빌드·퓨징 도구와 안전한 조회 범위를 지정합니다. 두 세션은 같은 장치에서 순차 실행합니다.
2. 에이전트가 빌드한 이미지의 ID와 해시, 퓨징 시점의 탭·포트 예약, 기존 이미지 백업,
   프로그래머의 검증 결과를 독립적으로 기록합니다. 별도 호스트의 프로그래머를 사용한다면
   해당 호스트와 에이전트가 담당한 작업을 구분합니다. 외부 실행기가 대신 예약하면 자동 예약 검증에서 제외합니다.
3. 프로브 연결이나 백업 중 리셋되면 **이전 펌웨어의 부팅 로그**가 수집될 수 있습니다.
   기록 완료 이후의 새 수신으로 판정합니다. Serial Lab에서는 `ID?`, `BUILD?`, `RTU` 순으로
   확인한 뒤 장치 1의 FC03으로 주소 0부터 두 레지스터를 읽을 수 있습니다.
   펌웨어가 다르면 그 제품의 검증된 명령만 사용합니다.
4. 실제 캡처의 연결 번호, 송신 횟수, 응답과 누락 여부를 대조하고 초기 연결 상태 복원과 예약 해제를
   별도로 확인합니다. 타임아웃이나 불확실한 결과를 이유로 기록·송신을 반복하지 않습니다.

### GUI 결과 알림 시간 초과

전송이나 설정 변경이 끝난 뒤 GUI의 결과 알림 또는 제어 반환을 각각 최대 2초 기다립니다.
`gui_timeout`이 반환돼도 이미 보낸 바이트나 적용한 설정은 유지됩니다. 오류 응답의
`data`와 캡처, 실제 상태를 먼저 확인하고 자동 재전송하지 않습니다. 대기 시간이 지나도
GUI가 제어를 실제로 반환할 때까지 해당 탭은 사용 중일 수 있습니다. 이 알림 시간 제한은
장치 응답 시간이나 외부 에이전트가 얻은 `reservationId`의 만료 시간과 별개입니다.

## 변수가 있는 빠른 명령

Windows와 Linux의 `quick list`, 로컬·SSH MCP의 `serial_list_commands`에서 `requiresInput: true`이면
Windows 앱에서 값을 입력하고 미리보기를 확인해야 한다. `quick run`과 `serial_command_run`은
이 항목에 대해 송신 전에 `command_requires_input`을 반환한다. 템플릿을 원문으로 전송하지 않는다.
목록의 변수 항목은 `command`가 빈 문자열이며 표시용 원문은 `template`으로 반환한다.
원문은 페이지 크기와 `revision` 계산에 포함된다. 변경 미리보기와 저장 결과에도 해당 항목은
`requiresInput: true`로 표시된다. 고정 명령의 응답 형식과 권한은 유지한다.

## 기능을 추가하거나 변경할 때

1. 위 표와 Windows CLI 도움말을 함께 수정합니다. 새 도구가 장치에 송신하거나 저장 내용을 변경하는지 먼저 구분합니다.
2. Core 입력 검사와 권한, GUI의 대상 확인, CLI 매핑과 MCP 스키마, SSH 허용 목록 및 Linux 파서를 함께 확인합니다.
   도구 목록에만 추가하거나 실행 경로에서만 허용하면 안 됩니다. 오프라인 연산과 조회·송신을 구분합니다.
3. 탭·포트·연결 번호, 재연결, 권한 축소, 이전 연결의 캡처·실행 기록 차단, Windows 파일 경로 제거를 검증합니다.
   새 시리얼 전송 경로에 자동 재시도를 추가하지 않습니다.
4. 두 스킬의 `SKILL.md`에는 작업 선택과 필수 주의사항을 두고, 상세 절차와 예제는 `references/`에서 관리합니다.
   Codex 0.177.1에서 안내문이 잘리지 않도록 패키징 시 머리말과 CRLF를 포함한 UTF-8 크기를 8,000바이트까지 허용합니다.
   `scripts/package_agent_plugin.ps1 -SyncOnly`로 통합 플러그인에 두 스킬의 원본을 동기화합니다.
   Windows와 Linux에 같은 `serial-monitor`를 설치해 MCP 자동 실행 없이 CLI를 사용하는지 확인합니다. 별도 등록한 Windows MCP도 검사합니다.
   Linux에서 플러그인 시작만으로 시리얼·터미널 공유 소켓을 점유하면 안 됩니다.
   Linux 도우미, 스킬이나 참고 문서를 교체하면 기존 배포본의 LF 기준 해시를 먼저 등록합니다.
   SSH 단독 설치의 문서 목록과 파일별 해시는 `SerialMonitor.Ssh/Agent/install_skill.py`에서 관리합니다. 사용자 수정본은 보존합니다.
   플러그인 버전 변경과 공개 배포는 별도로 진행합니다.
5. 빌드 작업 폴더에서 솔루션 테스트와 `scripts/test_agent_plugin.ps1`, Linux의
   `python3 -IB scripts/test_ssh_linux_skill.py`, `python3 -IB scripts/test_ssh_serial_agent.py`를 실행합니다.
   Windows에서는 Release 빌드와 WSL Python 3, Windows Python의 asyncssh가 준비되어 있으면
   `python -B scripts/test_ssh_shared_library.py`로 로컬 SSH 서버와 모의 장치를 연결해 시험합니다.
   고객 계정이나 실물 COM 포트에 접속하지 않습니다.

## 실제 OpenSSH와 WinUI를 함께 시험할 때

시험용 GUI와 `serialctl`의 별도 복사본에만 각 `*.runtimeconfig.json`의
`runtimeOptions.configProperties`에 `"SerialMonitor.UseTemporaryRuntimeStorage": true`를 설정합니다.
두 프로그램과 SSH 공유 작업자는 같은 시험용 `TEMP`를 사용해야 합니다. 이 설정에서는 CLI가
`%TEMP%\SerialMonitor.WinUI.Tests\automation\instances`만 조회합니다. 사용자 탭으로 자동 전환하지 않습니다.
설치본 설정은 변경하지 마세요.

1. 임시 계정으로 OpenSSH 서버를 열고 호스트 키를 대조합니다. 앱에서 SSH 스킬을 설치한 뒤
   Linux에서 실제 설치된 스킬과 도우미가 배포 원본과 같은지 확인합니다.
2. 격리한 탭 한 개와 가상 COM 쌍을 사용합니다. 별도 허용한 탭 전체 제어에서 상단 표의 도구를
   Linux CLI·공유 MCP 각각 터미널과 HEX로 실행합니다. 두 클라이언트가 공유 연결을 동시에 점유하지 않게 합니다.
3. 상대 포트에서 명령 원문과 줄 끝, HEX 바이트, DSR·CTS 변화를 기록합니다. Modbus 쓰기는 시험 전용
   레지스터에만 수행하고 새 읽기로 확인합니다. 캡처의 모든 페이지를 합쳐 주입한 응답과 대조합니다.
4. 재연결 후 이전 요청과 캡처·실행·통계 ID가 거절되는지 확인합니다. 시험용 명령·룰·시퀀스와 공유를 정리하고
   임시 서버·키를 폐기합니다. 결과에 사용한 빌드와 시험 장치를 명시합니다.

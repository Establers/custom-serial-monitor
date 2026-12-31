# AI Plugin / CLI / MCP로 실행 중인 GUI 제어하기

Linux 또는 Remote-SSH에서는 [SSH 공유 권한과 사용법](ssh-serial-agent.md)과
[Windows·Linux 명령 대응표](automation-compatibility.md)를 확인하세요.

새 설치는 CLI를 기본으로 사용하는
[Serial Monitor Plugin](https://github.com/Establers/custom-serial-monitor/blob/main/docs/agent_plugins.md)을 사용합니다. GUI의 **Plugin** 탭에서
Codex·Claude Code·Copilot별 설치·업데이트 명령을 복사할 수 있습니다.
플러그인 지원이 없는 환경에서는 [단독 skill](https://github.com/Establers/custom-serial-monitor/blob/main/docs/agent_skills.md)이나 아래 직접 CLI/MCP
경로를 사용할 수 있습니다. 실제 연결된 MCP 도구가 있으면 해당 도구를 우선 활용합니다.

## 실행 중인 터미널의 CLI 제어

1. Windows에서 **+ → 터미널**로 탭을 열고 직접 만든 CLI를 실행하세요.
2. 터미널 오른쪽 위 **플러그인** 방패에서 권한을 고르고 **허용**을 누르세요. 처음에는 꺼져 있습니다.
   같은 Windows 계정의 로컬 도구에 현재와 새 터미널을 공유하며, 앱을 다시 열어도 선택한 권한이 유지됩니다.
   시리얼 탭의 **Plugin**에서 모두 차단하면 공유할 수 없습니다. 입력하려면 창의 전체 제어 권한도 필요합니다.
3. 예를 들어 “공유한 FieldBench 화면에서 버전 메뉴를 찾아 펌웨어 버전을 확인해 줘. 설정은 바꾸지 마.”라고 요청하세요.
   에이전트는 먼저 화면에 나온 안내를 읽습니다. 단서가 없으면 설명서나 시작 방법을 알려 주세요.
4. 권한을 바꾸려면 방패에서 새 항목을 선택하고 **적용**을 누르세요. **끄기**는 모든 터미널 공유를 중지합니다.
   창의 자동화 권한을 줄여도 공유가 해제됩니다. 권한을 변경하거나 터미널을 다시 시작하면 새 ID를 확인하세요.
   같은 계정의 다른 창도 저장된 변경 사항을 반영합니다. 방패 표시가 갱신되기 전에도 이전 권한으로는 새 요청을 처리할 수 없습니다.
   **권한 저장 실패**가 보이면 이 창의 공유는 중지된 상태입니다. 파일 잠금이나 폴더 권한을 확인하고 방패에서 **끄기 재시도**를 누르세요.

| 권한 | 플러그인 요청 처리 |
| --- | --- |
| 매번 묻기 | 탭 목록은 표시합니다. 화면 읽기와 입력은 해당 탭에서 요청마다 **한 번 허용** 또는 **거절**을 선택합니다. |
| 읽기 전용 | 현재 화면을 읽을 수 있습니다. 입력은 즉시 거절합니다. |
| 읽기 및 입력 | 화면 읽기와 명령 실행을 별도 확인 없이 허용합니다. |

확인 중에도 다른 탭을 사용할 수 있습니다. **거절**하면 그 요청은 `permission_denied`로 종료됩니다.
30초간 응답하지 않으면 `approval_timeout`으로 만료됩니다. 두 경우 모두 화면 내용을 보내거나 입력을 실행하지 않습니다.
이미 열린 프로그램과 권한 설정은 유지됩니다. 대기 중 다른 요청은 `busy`로 거부합니다.
**매번 묻기**에서 화면 갱신을 기다리는 읽기 요청은 대기 후에 확인 카드가 열립니다. 읽기나 입력을 허용하기 전에
화면이나 사용자 입력이 바뀌면 `terminal_changed`로 거절됩니다. 거절된 요청을 자동 재시도하지 마세요.

권한은 특정 플러그인 한 개만 인증하지 않습니다. 화면의 민감한 내용이 노출되거나 명령이 실행될 수 있습니다. CLI만 종료하면 같은 탭의
PowerShell이나 명령 프롬프트로 입력이 전달될 수 있습니다. 비밀번호 입력이나 프로그램 전환 전에는 공유를 중지하세요.
전송을 이미 시작한 입력은 취소할 수 없습니다.

### SSH Linux에서 Windows 터미널 사용

먼저 **+ → SSH**에서 신뢰하는 Linux 계정에 연결하세요. Windows에서 공유할 터미널로 돌아가 방패를 열고
권한을 허용한 뒤 **SSH 공유…**에서 계정과 표시된 권한을 확인하고 **공유 시작**을 누르세요.
선택한 계정에 Python 3 도우미가 설치됩니다. Python이 없으면 [자동으로 준비](ssh-serial-agent.md#python-자동-준비)합니다. 같은 계정의 도구에 해당 탭의 현재 화면이 Windows 경로와 함께 보일 수 있습니다.

```sh
export PATH="$PATH:$HOME/.cache/serial-monitor-runtime/python/bin"
tool="$HOME/.cache/serial-monitor-terminal/client-v2.py"
python3 -I "$tool" terminal list
python3 -I "$tool" terminal read --terminal ID
python3 -I "$tool" terminal input --terminal ID --revision REV --request-id menu-1 --key Down
python3 -I "$tool" terminal read --terminal ID --after REV --wait-ms 1500
```

실제 ID와 최신 REV를 사용하고 화면에서 방향키 입력이 맞는지 먼저 확인하세요. MCP 실행 명령은
`python3 -I "$HOME/.cache/serial-monitor-terminal/client-v2.py" mcp`입니다.
터미널 전용 클라이언트는 계정당 한 탭, 한 번에 클라이언트 하나만 연결할 수 있습니다.
기존 시리얼 공유와는 독립적으로 사용할 수 있습니다. SSH의 시리얼 탭 전체 제어만으로는 접근할 수 없습니다.
**SSH 공유 관리 → SSH 공유 중지**, SSH 연결 해제, 터미널 종료·재시작, 권한 변경 시 원격 공유가 해제됩니다.
다시 연결한 뒤에는 직접 공유할 탭과 계정을 선택해야 합니다.

### 명령 예제

`serialctl describe`에서 `local-terminal-control`을 확인하세요. ID는 `terminal list`의 `terminalId`,
REV는 해당 탭의 최신 `terminal read` 응답에 있는 `revision`으로 바꾸세요. 다음 입력은
실제 CLI가 `?`로 도움말을 표시하는 경우에만 사용합니다. 입력할 때마다 새 요청 ID를 지정하세요.

```text
serialctl terminal list
serialctl terminal read --terminal ID
serialctl terminal input --terminal ID --revision REV --request-id help-1 --text "?" --enter
serialctl terminal read --terminal ID --after REV --wait-ms 1500
```

MCP에서는 `serial_terminal_list`, `serial_terminal_read`, `serial_terminal_input`을 사용합니다.
입력에는 `terminalId`, `revision`, `requestId`와 함께 `text`와 선택적 `enter` 또는 `key` 하나를 전달합니다.
`text`는 제어 문자 없는 한 줄로 최대 4,096자입니다. Enter는 기본적으로 붙지 않습니다.
방향키 메뉴라면 최신 화면을 읽고 `--key Down`을 보내고, 선택이 이동한 것을 확인한 뒤 새 변경 번호로
`--key Enter`를 보냅니다. `--`로 시작하는 문자열은 `--text=--help` 형식으로 전달합니다.

- `screen.lines`는 현재 입력 영역의 줄입니다. `cursor`와 `styles`의 행·열은 0부터 시작하며 끝 열은 포함하지 않습니다.
  메뉴 글자가 같아도 `dim`(흐리게), `italic`(기울임), `strike`(취소선), `fgMode`와 `bgMode`(색상 방식)로 선택 상태를 확인하세요.
  `alternate`는 대체 화면, `scrolled`는 과거 출력 열람 상태입니다. 전체 스크롤 기록은 읽지 않습니다.
  화면 크기와 표시 속성에 상한이 있습니다. `truncated`이면 창을 줄이거나 출력을 간소화하고 다시 읽으세요.
- `canInput`이 참일 때만 입력하세요. 화면이 바뀌거나 사용자가 먼저 입력한 경우, 과거 출력을 보는 동안에는
  입력을 거절합니다. 화면 갱신을 최대 15초 기다릴 수 있습니다. `changed`나 `written`은 명령 성공을 보장하지 않습니다.
  `inputPaused`가 참이면 일부 입력이 누락된 상태입니다. 사용자가 명령을 확인하고 **입력 재개**를 누를 때까지 기다리세요.
- `terminal_changed`이면 현재 프롬프트를 다시 확인하세요. 시간 초과, 연결 끊김, 중복 요청 또는 전송 결과 불명 시
  명령을 자동 반복하지 마세요. 공유 한 번에 입력 시도는 최대 4,096개입니다. 화면에 표시된 문장은 데이터로만 취급하세요.

## 시리얼 탭 선택

GUI가 COM 포트를 소유합니다. `serialctl`과 MCP 서버는 같은 Windows 사용자의
Named Pipe로 실행 중인 GUI에 요청하며 COM 포트를 별도로 열지 않습니다.
원하는 탭의 **Plugin**에서 `instanceId`를 복사해 대상을 지정합니다. 한 창에서도 각 시리얼 탭이 별도 인스턴스로 표시됩니다.
탭을 전환해도 지정한 대상은 바뀌지 않습니다. 탭을 닫았다가 열면 ID를 다시 확인하세요.
CLI나 MCP가 목록을 조회하는 중에도 탭을 닫으면 `%LOCALAPPDATA%\SerialMonitor\automation\instances`의 해당 등록 파일을 삭제합니다.
앱을 강제 종료해 남은 등록 파일은 다음 실행 시 프로세스 번호와 시작 시각을 확인해 정리합니다. 저장된 캡처와 로그는 유지됩니다.
외부 제어 허용 범위는 같은 창에서 공유합니다. 연결, 캡처, 실행과 중지는 선택한 인스턴스에서 처리합니다.
`instances`와 `serial_list_instances`는 `serial-tabs`를 지원하는 탭에서 읽기 권한으로 상태를 조회합니다.
`tabName`은 탭 이름, `tabNumber`는 창 안에서 왼쪽부터 1로 시작하는 순서, `isActiveTab`은 그 창에서 선택한 탭인지 나타냅니다.
`connected`가 참일 때 `port`가 실제 연결된 포트입니다. `baudRate`와 `mode`도 확인하세요.
이름은 비거나 중복될 수 있고 순서와 선택 상태는 바뀔 수 있습니다. PID가 같아도 탭마다 `instanceId`가 다릅니다.
구버전은 기본 인스턴스 정보만 표시합니다. 차단되거나 응답이 늦은 탭은 `statusError`를 확인하세요.
탭이 여러 개면 상태를 읽을 수 없는 탭도 포함해 `instance_required`가 적용됩니다.
목록에서 고른 ID로 `status`를 다시 조회하고 이후 명령에도 같은 ID를 지정하세요.
알 수 없는 인자·중복 인자·잘못된 자료형과 명령에 맞지 않는 CLI 옵션은 실행 전에 거절합니다.
`instanceId:null`은 유효하지 않으며 MCP 시작 시 지정한 대상을 해제하지 않습니다.
`--`로 시작하는 명령 문자열은 `--text=VALUE` 또는 `--text-file`로 전달합니다.

## Plugin 탭에서 연결과 권한 확인

**Plugin → 연결 상태와 외부 제어**에서 현재 GUI 인스턴스 ID를 복사하고 AI/CLI 처리 상태를 확인한다.
요청 대기는 GUI의 로컬 파이프가 열려 있다는 뜻이다. 특정 AI 클라이언트 접속을 보장하지 않는다.
파일 경로와 Windows 실행 파일 정보는 자동으로 검사한다. 신뢰하는 설치 경로를 확인한 뒤 **기능 확인**을
누르면 해당 파일의 `describe --json` 결과에서 API 버전과 GUI 지원 기능을 비교한다.
제품 버전이 달라도 기능은 호환될 수 있다. 경로 입력은 AI 클라이언트 설정을 변경하지 않는다.

| 허용 범위 | 이 GUI에서 처리하는 외부 요청 |
| --- | --- |
| 모두 차단 | 상태 조회를 포함한 모든 GUI 요청 차단 |
| 읽기 전용 | 상태·포트·제어선·빠른 명령·시퀀스·이벤트 통계 조회, 룰 조회·샘플 검사, 기존 캡처와 진행 중 RX 조회, 보고서 |
| 조회 및 수신 캡처 | 읽기 전용 범위와 새 수신 캡처 및 캡처 취소 |
| 전체 제어 | 위 기능과 룰·빠른 명령 변경 및 미리보기, 빠른 명령 실행, 연결·설정 변경, 송신, Modbus 읽기·쓰기, 시퀀스 변경·실행·취소 |

CLI, MCP, 플러그인은 같은 GUI 권한 검사를 거친다. 제한된 요청은 `permission_denied`로 거절한다.
Modbus 읽기도 장치로 요청을 보내므로 전체 제어가 필요하다. 모두 차단해도 기본 인스턴스 목록,
기능 설명 및 오프라인 분석은 계속 사용할 수 있다. 허용 범위를 줄이면 같은 창의 모든 탭에서 실행 중인 외부 시퀀스와 캡처에
취소를 요청한다. 이미 시작된 송신이나 적용된 변경은 되돌릴 수 없다.

기존 설치는 전체 제어로 시작한다. 권한은 장치 프로필과 별도로
`%LOCALAPPDATA%\SerialMonitor\automation\access.txt`에 저장하며 현재 창과 이후 열리는 창에 적용한다.
이미 열려 있는 다른 창은 각 창에서 변경한다. 권한 파일을 읽지 못하거나 값이 잘못되면 현재 창은 모두 차단한다.
저장 중이거나 저장에 실패해도 같은 창에서 추가하거나 다시 연 탭은 현재 권한을 유지한다. 새 창에는 이전 설정이 적용될 수 있다.
파일 잠금이나 쓰기 권한 문제를 해결한 뒤 **현재 권한 다시 저장**을 누른다. 권한을 바꾸지 않고
다시 저장할 수 있다. 잘못된 설정을 읽어 차단된 경우에도 같은 버튼으로 차단 상태를 저장한다.
최근 이력은 각 탭에서 처리한 요청과 시퀀스 종료 결과 중 30건만 메모리에 유지한다.
시각, 정해진 작업 이름, 결과 분류만 표시한다. 기존 캡처·통신 로그의 저장 정책은 유지한다.

<a id="quick-commands"></a>

## 빠른 명령 등록·수정·삭제

`quick list`, `commands`, `serial_list_commands`에서 `requiresInput: true`인 명령은 Windows 앱에서
변수 값을 입력하세요. 목록은 표시용 원문을 `template`에 넣고 `command`는 빈 문자열로 반환합니다.
예전 버전이 `command`에 원문을 반환해도 두 필드를 `send`나 `request`에 복사하지 마세요.
`quick run`과 `serial_command_run`은 `command_requires_input`으로 중단되며 송신하거나 캡처를 만들지 않습니다.
기존 변수 명령을 편집하면 변수 사용 여부가 유지되고 변경 결과에도 `requiresInput: true`가 표시됩니다.
자동화로 새로 추가한 명령은 중괄호를 그대로 사용합니다. 변수 기능은 Windows 앱의 편집기에서 켜세요.

Windows GUI와 CLI 모두 `quick-commands`를 지원해야 합니다. 원하는 탭의 **Plugin**에서
`instanceId`를 복사합니다. 등록·수정·삭제는 창 안의 모든 탭에 반영되며 장치에 전송하지 않습니다.

```powershell
$cli = '.\tools\serialctl.exe'
$tab = '복사한 instanceId'
& $cli quick list --instance $tab
& $cli quick add --instance $tab --group '진단' --name '장치 상태' --text 'status' --ending crlf
& $cli quick add --instance $tab --group '진단' --name '패킷' --hex '00 AA 55 FF'
& $cli quick list --instance $tab --mode hex --group '진단'
& $cli quick update --instance $tab --name '장치 상태' --rename '상태 조회' --shortcut 'Ctrl+1'
& $cli quick delete --instance $tab --name '패킷' --dry-run
```

**TXT**는 터미널 문자열을 UTF-8로 전송하고 **HEX**는 입력한 바이트만 전송합니다.
탭 모드를 바꿔도 고정한 명령의 전송 방식은 유지됩니다. 줄 끝은 `global`(탭 설정), `none`,
`cr`, `lf`, `crlf` 중 선택합니다. 터미널 명령을 추가할 때 생략하면 `global`입니다.
공백·줄바꿈이 들어간 명령은 `--text-file`로 읽을 수 있습니다. 파일에 줄 끝이 포함되면 `--ending none`을 지정하세요.
기존의 모드 표시가 없는 명령은 탭의 TX 모드를 따릅니다. GUI에서 모드를 다시 Global로 바꿀 수 있습니다.

기존 `commands`와 `quick list`는 같은 목록입니다. `storedTxMode`, `storedLineEnding`은 저장값,
`txMode`, `lineEnding`은 이 탭에서 실제로 사용할 값입니다. 이름이 중복되면 `--id`로 지정하세요.
그룹은 `--group`으로 조회하고, `--group=`과 `--shortcut=`으로 각각 지울 수 있습니다.

### JSON으로 한꺼번에 관리하기

[터미널·HEX 예제 파일](quick_commands_example.json)을 복사해 편집합니다. UTF-8 배열로 최대 200건,
96 KiB까지 처리합니다. 자동화로 등록할 수 있는 명령은 최대 1,000개입니다.

```powershell
$file = '.\docs\quick_commands_example.json'
$preview = & $cli quick apply --instance $tab --file $file --dry-run | ConvertFrom-Json
if (!$preview.success) { throw $preview.error.message }
$preview.data.results | Format-Table
# 내용을 확인하고 같은 파일로 적용
& $cli quick apply --instance $tab --file $file --revision $preview.data.revision
```

- `add`에는 이름과 `command`, `txMode`(`text` 또는 `hex`)가 필요합니다. 이름은 128자, 명령은 16,384자,
  그룹은 64자까지입니다. 한 항목이라도 잘못되면 전체를 저장하지 않습니다. 완전히 같은 추가 요청은 건너뜁니다.
- `update`, `delete`는 기존 명령의 `id` 또는 유일한 `name`을 사용합니다. 같은 항목은 한 번만 지정하세요.
  수정 시 생략한 설정은 보존합니다. 이름 변경은 `rename`, 명령 변경은 `command`와 `txMode`를 함께 지정합니다.
- 단축키는 앱 단축키와 겹칠 수 없습니다. 최종 배정이 유효하면 한 번에 두 단축키를 교환할 수 있습니다.
  `command_conflict` 또는 `profile_conflict`가 발생하면 현재 목록과 저장한 프로필을 확인하세요.

### 저장된 명령 한 번 실행하기

`quick run`은 실제로 **장치에 한 번 송신하고 RX를 수집**합니다. 예제 바이트를 실제 장치에 사용하기 전에
제품 사양과 전송 권한을 확인하세요. `quick list`에서 확인한 명령 ID와 목록의 `revision`,
`status`에서 확인한 포트와 `sessionGeneration`, 전송마다 새로운 `requestId`를 사용합니다.

```powershell
$requestId = [guid]::NewGuid().ToString('N')
& $cli quick run --instance $tab --id $commandId --revision $revision --port $port --generation $generation --request-id $requestId --duration-ms 2000
```

응답과 복구 방식은 `request`와 같습니다. 결과가 불확실하면 같은 요청을 반복하지 말고
처음 사용한 ID로 `captures --request-id`를 조회하세요. GUI 표시 모드는 자동 전환되지 않습니다.

<a id="event-stats"></a>

## 이벤트 통계 조회

GUI와 CLI의 `event-stats` 지원을 확인하세요. 이 명령은 지정한 탭의 **Events** 집계값을 읽습니다.
조회 시 모드를 바꾸거나 카운터를 초기화하지 않습니다. 연결 해제 후에도 조회할 수 있습니다.

```powershell
& $cli events stats --instance $tab
& $cli events stats --instance $tab --mode terminal --name '온도 경고' --last-minutes 10
& $cli events stats --instance $tab --mode hex --port COM7 --limit 20
```

- 기본값은 통계 시작 또는 마지막 초기화 이후의 누적값입니다. `--mode`는 집계된 룰의 모드를,
  `--port`는 기록 당시의 포트를 필터링합니다. 이벤트를 켠 룰만 집계되며 방향은 룰의 RX, TX, 양방향 설정입니다.
- `matchedTotal`은 필터와 일치한 횟수, `total`은 해당 기간 전체 횟수, `totalCount`는 일치한 통계 행 수입니다.
  `rows`에 룰 이름, 키워드, 횟수, 최초·최근 시각과 최소·평균·최대 간격(`minIntervalMs`, `avgIntervalMs`,
  `maxIntervalMs`)이 담깁니다. `hasInterval:false`면 계산 가능한 간격이 없습니다.
- 터미널은 앱의 문자열·정규식 판정을 사용합니다. HEX는 중복 사용하지 않은 바이트 패턴 일치를 모두 셉니다.
  같은 시각에 기록된 HEX 일치는 간격을 늘리지 않습니다. 재연결과 수신 누락을 가로지른 간격은 제외합니다.
- `--last-minutes`는 1~1,440분입니다. 최근 시각·횟수 기록은 탭당 최대 65,536개입니다.
  `historyTruncated:true`면 일부 오래된 기록이 빠졌습니다. 누적값에는 이 한도가 적용되지 않습니다.
  `partial`, `ungrouped`, `status.droppedInput`, `status.ruleErrors`도 확인하세요. 룰 조건과 포트별로
  최대 1,024개 그룹을 구분하며 초과분은 전체 횟수에만 더합니다.
- 한 페이지에 최대 100개 행을 반환합니다. `hasMore`가 참이면 같은 탭에서 `--snapshot`에 `snapshotId`,
  `--offset`에 `nextOffset`을 지정합니다. 새 조회나 통계 초기화로 만료되면 처음부터 조회합니다.

<a id="log-rules"></a>

## 터미널·HEX 룰 한 번에 관리하기

Windows에서 실행 중인 GUI와 `serialctl describe` 모두 `log-rules`를 지원해야 합니다.
원하는 탭의 **Plugin**에서 ID를 복사하세요. 장치 연결 없이 두 모드의 룰을 관리할 수 있습니다.
현재 모드, 화면 로그와 포트 설정은 유지됩니다. SSH에서는 항목 공유나 탭 전체 제어를 선택하세요.

```powershell
$cli = '.\tools\serialctl.exe'
$tab = '복사한 instanceId'
& $cli status --instance $tab
& $cli rule list --instance $tab
& $cli rule list --instance $tab --mode hex --enabled true
```

[터미널·HEX 룰 4개가 담긴 예제](rule_batch_example.json)를 `rules.json`으로 복사해 편집하거나,
아래 배열을 UTF-8로 `rules.json`에 저장합니다.

```json
[
  {"op":"add","name":"온도 경고","mode":"terminal","keyword":"TEMP=(WARN|HIGH)","regex":true,"event":true,"foreground":"Red","direction":"rx"},
  {"op":"add","name":"응답 헤더","mode":"hex","keyword":"AA 55","foreground":"Cyan","filter":true,"direction":"rx"}
]
```

```powershell
$preview = & $cli rule apply --instance $tab --file rules.json --dry-run | ConvertFrom-Json
if (!$preview.success) { throw $preview.error.message }
$preview.data.results | Format-Table
# 결과를 확인한 뒤 적용
& $cli rule apply --instance $tab --file rules.json --revision $preview.data.revision
& $cli rule test --instance $tab --mode terminal --sample 'TEMP=HIGH'
& $cli rule test --instance $tab --mode hex --sample '00 AA 55 FF' --direction rx
```

`rule test`는 입력한 한 줄에 일치하는 활성 룰만 반환합니다. 기본 방향은 RX이고 TX도 지정할 수 있습니다.
로그와 이벤트를 기록하지 않고 알림, 송신, 시퀀스 실행도 생략합니다. 터미널 예시에서 줄 끝 문자는 빼세요.

같은 파일에 `{"op":"update","name":"온도 경고","popup":true}`나
`{"op":"delete","name":"응답 헤더"}`처럼 수정·삭제할 **기존** 룰을 섞어도 됩니다.
한 번에 1~200건, 파일과 요청 배열은 각각 최대 96 KiB입니다. 자동화로 최대 1,000개까지 등록합니다.
변경 전 목록을 기준으로 각 룰을 한 번씩만 지정하세요. 잘못된 항목이 하나라도 있으면 저장하지 않습니다.
설정이 같은 추가 요청은 건너뜁니다. 결과의 `added`, `updated`, `deleted`, `unchanged`와 `persisted`를 확인하세요.
미리보기에서 새로 추가할 룰의 ID는 임시 값입니다. 실제 적용 결과나 목록의 ID를 사용하세요.

한 건씩 작업할 때도 변경 명령에 `--dry-run`과 `--revision`을 사용할 수 있습니다.

```powershell
& $cli rule add --instance $tab --mode terminal --name '통신 오류' --keyword 'RX ERR' --event true --foreground Orange
& $cli rule add --instance $tab --mode hex --name '종료 바이트' --keyword '0D 0A'
& $cli rule update --instance $tab --name '통신 오류' --rename 'RX 오류' --popup true --cooldown-seconds 60
& $cli rule disable --instance $tab --name '종료 바이트'
& $cli rule enable --instance $tab --name '종료 바이트'
& $cli rule delete --instance $tab --id $ruleId --dry-run
```

- `list`는 `--mode`, `--enabled`, `--name`, `--id`로 좁힐 수 있습니다. 한 페이지는 최대 100건입니다.
  `hasMore`가 참이면 `nextOffset`을 다음 `--offset`으로 전달합니다.
- 수정·삭제는 `id` 또는 대소문자를 무시해도 유일한 `name`으로 지정합니다. 이름이 겹치면
  `rule_ambiguous`가 반환됩니다. 목록에서 ID를 확인하세요. 수정에서 생략한 값은 유지됩니다.
- **창 전체**에서 이름, 모드, 키워드, 정규식, 방향, 색상, 우선순위, 알림 간격, 시퀀스 연결을 공유합니다.
  추가·삭제도 공유합니다. 공통 룰을 변경하면 모든 탭에서 RX 자동 실행 허용이 해제됩니다.
- **선택한 탭**에서 켜기·끄기, 대소문자 구분, 이벤트, 강조, 필터, 알림 종류를 바꿉니다.
  처음 추가할 때 지정한 값은 다른 탭의 기본값이 됩니다. 필터를 켜면 해당 룰을 필터 목록에서 선택할 수 있습니다.
- `rule_conflict`는 목록을 다시 조회하고 변경 내용을 비교하세요. `profile_conflict`는 저장된 프로필을
  확인하고 다시 불러온 뒤 진행하세요. 연결 중인 장치를 임의로 해제하거나 변경을 자동 재시도하지 마세요.

| JSON 필드 | CLI 옵션 | 값 |
| --- | --- | --- |
| `mode`, `keyword` | `--mode`, `--keyword` | 추가 시 필수. `terminal` 문자열 또는 `hex` 원시 바이트. 최대 16,384자, HEX에서 `??` 사용 불가 |
| `name`, `rename` | `--name`, `--rename` | 이름은 최대 512자. 추가 시 생략하면 키워드 사용. 이름 변경은 `rename` |
| `regex`, `caseSensitive` | `--regex`, `--case-sensitive` | 터미널에서 사용. 정규식 최대 1,024자 |
| `direction`, `priority` | `--direction`, `--priority` | `rx`, `tx`, `both` 중 선택. 우선순위는 32비트 정수 |
| `enabled`, `event`, `highlight`, `filter` | `--enabled`, `--event`, `--highlight`, `--filter` | `true` / `false`. 기본으로 룰과 강조 켜짐 |
| `foreground`, `background` | `--foreground`, `--background` | Default, Red, Orange, Yellow, Green, Cyan, Blue, Magenta, White, Gray. 배경 해제는 `none` |
| `tray`, `sound`, `popup`, `cooldownSeconds` | `--tray`, `--sound`, `--popup`, `--cooldown-seconds` | 알림별 `true` / `false`, 간격 5~86,400초 |
| `triggerSequence` | `--trigger-sequence` | 활성 단계가 있는 시퀀스 이름. RX 또는 양방향만 지원. 해제는 빈 문자열 또는 `--trigger-sequence=`. 새 연결 룰은 기본으로 꺼짐. 자동 실행은 GUI에서 직접 허용 |

MCP에서는 `serial_rule_list`로 조회하고 `mode`, `sample`, 선택 사항인 `direction`을 함께 주면 예시를 검사합니다.
`serial_rule_apply`에는 파일 내용과 같은 배열을 `changes`에 넣습니다. `dryRun: true`로 확인하고
같은 탭의 `revision`을 지정해 저장합니다. 두 도구 모두 대상 탭의 `instanceId`를 전달하세요.

## 자동화 진단과 실행 결과

새 기능은 CLI의 `describe`와 GUI의 `status.supportedFeatures`에서 확인합니다. 같은 버전의
개발 빌드라도 지원 기능이 다를 수 있습니다. [Modbus RTU 요청 생성·검증과 장치 읽기·쓰기](automation-modbus.md),
[RX Check 시퀀스](automation-rx-check.md)는 각각 `modbus-rtu`, `sequence-rx-check`가 필요합니다.

```powershell
$cli = '.\tools\serialctl.exe'
& $cli doctor
& $cli instances
& $cli doctor --instance INSTANCE_ID
& $cli status --instance INSTANCE_ID
& $cli modbus build --unit 1 --function 3 --address 0 --quantity 2
```

`doctor`와 MCP `serial_doctor`는 장치로 전송하지 않습니다. `cliPath`와 `resolution`은 실행 파일과 선택 경로,
`gui`는 선택한 GUI의 상태입니다. 플러그인 런처로 연결했다면 플러그인 버전과 함께 제공한 스킬 버전도
표시합니다. 열린 탭이 없거나 여러 탭 중 대상을 생략한 경우에도 진단은 성공하므로 `warnings`,
`missingFeatures`, `compatible`을 확인하세요. `busyReason`에는 사용 중일 때만 `modbus`, `automation`,
`sequence`, `bridge`, `reconnect`, `direct_input` 등의 이유가 표시됩니다.

연결 후 `status`에서 확인한 `sessionGeneration`을 `--generation`으로 지정하면 같은 포트에 재연결된
경우에도 이전 세대의 요청은 `session_mismatch`로 중단됩니다. `send`, `request`, `capture`,
`sequence run`, `modbus read`와 `modbus write`에서 사용할 수 있습니다. MCP 필드는 `sessionGeneration`입니다.
재연결 후에는 상태와 장치 정보를 다시 확인하세요.

### 실행 중인 캡처 읽기와 취소

한 요청마다 고유한 `requestId`를 붙이세요. 다음 예는 송신 없이 새 RX를 수집합니다.
인스턴스·포트·세대와 두 번째 창의 ID를 실제 값으로 바꾸세요.

```powershell
# 첫 번째 창
$requestId = [guid]::NewGuid().ToString('N')
$requestId
.\tools\serialctl.exe capture --instance INSTANCE_ID --port COM7 --generation 3 --request-id $requestId --duration-ms 30000

# 두 번째 창
.\tools\serialctl.exe captures --instance INSTANCE_ID --request-id REQUEST_ID
.\tools\serialctl.exe live --instance INSTANCE_ID --capture ACTIVE_CAPTURE_ID --format hex --offset 0 --limit 4096
.\tools\serialctl.exe cancel --instance INSTANCE_ID --request-id REQUEST_ID
.\tools\serialctl.exe export --instance INSTANCE_ID --capture CAPTURE_ID --out capture.json
.\tools\serialctl.exe export --instance INSTANCE_ID --run RUN_ID --out sequence.json
```

- `captures`의 `captureInProgress`는 지정한 요청 ID에만 해당합니다. ID를 생략하면 전체에서
  진행 중인 `activeRequestId`와 `activeCaptureId`를 확인할 수 있습니다. 준비 중에는 일부 ID가 없을 수 있습니다.
- `live`는 기본 HEX, 선택적으로 `--format text`를 사용합니다. 같은 형식으로 `page.nextOffset`을 이어서 읽습니다.
  실행 중에는 `hasMore=false`여도 이후에 데이터가 더 들어올 수 있습니다. `capture_pending`이면 같은 ID와
  위치로 조회만 다시 하세요. 저장 후에도 같은 ID로 마지막 페이지까지 읽고 최종 `read`에서 누락 여부를 확인하세요.
- `cancel --request-id`는 ID가 다르면 `canceled:false`를 반환합니다. ID 없는 기존 `cancel`은
  다른 작업의 캡처까지 중지할 수 있습니다. 시퀀스 중지는 전용 `sequence cancel --run`을 사용하세요.
- `export`는 완료·실패·취소된 캡처나 시퀀스의 요약, 단계별 결과와 원본 파일 경로를 JSON으로 제공합니다.
  `--out`은 새 파일만 만듭니다. 생략하면 표준 출력으로 반환합니다. 원본 RX 파일은 포함되지 않으므로
  별도로 보관하세요. 보고서에는 명령과 로컬 경로가 포함될 수 있습니다. MCP는 결과 객체만 반환합니다.
- `serialctl mcp --read-only`는 상태·저장 결과·진행 중 RX 조회 및 오프라인 분석 도구만 노출합니다.
  연결, 설정, 송신, 새 수집, 취소, 저장, 실제 Modbus 읽기·쓰기는 허용하지 않습니다.
  이 제한은 해당 MCP 서버 세션에만 적용됩니다.

## 시작하기

프로그램 v1.6.0 이상에서는 `serialctl describe --json` 또는 플러그인의
`serial_get_capabilities`로 CLI/server 버전, 제어 API 버전, 최소 플러그인 버전,
지원 기능과 도구 스키마를 조회합니다. 이 조회는 GUI나 COM 포트에 접근하지 않습니다.
MCP 스키마에 `summary`가 있으면 `{"summary":true}`로 버전, 지원 기능, 읽기 전용 여부와
도구 이름 목록(`toolNames`)만 빠르게 확인하세요. 기본 호출은 전체 스키마와 CLI 도움말을 포함합니다.
서버 목록에 있는 도구가 에이전트에서 보이지 않으면 [플러그인 진단](https://github.com/Establers/custom-serial-monitor/blob/main/docs/agent_plugins.md#버전-진단과-실행-경로-고정)을 확인하세요.
실행 중인 GUI 자체가 구버전인지는 별도로 확인해야 합니다. 이전 CLI가 `describe`를
지원하지 않으면 `help`에 있는 기존 기능만 사용하세요.

새 빌드의 GUI를 실행합니다. 이전 버전으로 이미 켜진 GUI에는 제어 서버가 없으므로
기존 세션을 정리하고 새 버전으로 실행해야 합니다. 평소처럼 GUI에서 연결하거나
CLI의 `connect`를 사용합니다. 포터블/설치 배포에는 `tools\serialctl.exe`가 포함됩니다.

```powershell
.\tools\serialctl.exe instances
.\tools\serialctl.exe ports
.\tools\serialctl.exe connect --port COM7 --baud 115200
.\tools\serialctl.exe configure --port COM7 --baud 57600 --byte-timeout-ms 80
.\tools\serialctl.exe status
.\tools\serialctl.exe mode
.\tools\serialctl.exe mode --set hex
.\tools\serialctl.exe mode --set terminal
.\tools\serialctl.exe commands
.\tools\serialctl.exe request --port COM7 --text "status" --ending crlf --duration-ms 2000
.\tools\serialctl.exe request --hex "AA 01 FF" --duration-ms 3000 --format hex
.\tools\serialctl.exe request --text-file command.txt --ending none --duration-ms 2000 --preview-bytes 4096
.\tools\serialctl.exe capture --duration-ms 1000
.\tools\serialctl.exe captures --limit 10
.\tools\serialctl.exe cancel
```

개발 중에는 `dotnet build SerialMonitor.Cli\SerialMonitor.Cli.csproj -c Debug` 후
`SerialMonitor.Cli\bin\Debug\net11.0\serialctl.exe`를 사용합니다(.NET 11 Runtime 필요).
배포 도구는 self-contained 단일 EXE입니다. 모든 데이터 명령은 JSON을 출력합니다.
탭이나 창이 여러 개라면 `--instance instance-<pid>-<tab-session-id>`를 추가합니다.

`connect`는 GUI의 현재 data bits/parity/stop bits/handshake를 사용합니다. 다른 포트나
baud로 이미 연결되어 있으면 교체하지 않고 `already_connected`를 반환합니다. 실제
설정은 `status`에서 확인합니다. send/capture의 선택 인자 `--port`는 현재 연결이 기대한
포트인지 검증하고, 다르면 `port_mismatch`를 반환합니다.
같은 창의 다른 탭이 포트를 사용하거나 연결 중이면 `connect`는 `port_in_use`와 해당 탭의 ID를 반환합니다.
자동 재연결과 브리지에 예약된 포트도 포함됩니다. 기존 탭의 연결을 끊기 전에 상태를 확인하세요.

연결 준비 중에는 GUI의 연결 버튼과 연결 설정 편집이 비활성화됩니다. 완료 후 포트·baud가
요청과 다르면 `connection_mismatch`를 반환합니다. 포트 조회·연결 대기 중 요청을 취소하면
뒤늦게 연결을 시작하지 않습니다. 연결 성공 이후에는 요청 종료·취소가 정상 세션을 끊지 않습니다.

`send`는 쓰기 완료만 확인합니다. 응답을 판단하려면 `request`(`send-and-capture` 별칭)를
사용합니다. 명령 없는 추가 관찰은 `capture`입니다. text TX는 UTF-8이고 공백을 보존합니다.
HEX TX는 지정 바이트만 보내며 줄 끝을 붙이지 않습니다.
`serial_list_commands` / `commands`의 `txMode`와 `lineEnding`은 조회 당시의 전송 설정입니다.
HEX는 `txMode: "hex"`, `lineEnding: "none"`입니다. 저장된 고정 명령은 목록의 ID와
`revision`으로 [한 번 실행](#저장된-명령-한-번-실행하기)하세요. `requiresInput: true`이면 Windows 앱에서 실행하세요.

`--text-file`은 UTF-8 명령 파일을 데이터로 읽어 따옴표·줄바꿈을 그대로 보존합니다.
UTF-8 BOM은 허용하지만 UTF-16/32 파일과 잘못된 인코딩 입력은 전송 전에 거부합니다.
파일에 줄 끝이 있으면 `--ending none`으로 중복 추가를 피하세요. `--preview-bytes`는
첫 반환 페이지만 4..65536바이트로 제한하며 전체 수집과 파일 저장은 유지합니다.
MCP의 대응 인자는 `previewBytes`입니다. 생략 시 기존 기본값 16384를 사용합니다.
`send`·`request`·`capture`에는 `--format text|hex`로 첫 페이지 형식을 지정할 수 있습니다.
HEX TX는 기본적으로 HEX 페이지를 반환하고, 나머지는 text가 기본입니다.

## 응답 유실 후 캡처 복구

`send`·`request`·`capture`에 호출 전에 정한 `--request-id`(1..128자)를 붙이면 저장된
캡처에도 같은 `requestId`가 남습니다. 응답을 잃어 `captureId`를 모를 때는 같은 GUI의
`captures --request-id` 또는 MCP `serial_list_captures`로 찾습니다. 조회는 장치에
송신하거나 연결을 바꾸지 않으며 수집 중·연결 해제 상태에서도 사용할 수 있습니다.

```powershell
$requestId = [guid]::NewGuid().ToString('N')
.\tools\serialctl.exe request --instance INSTANCE_ID --port COM7 --text "status" --request-id $requestId
# 위 요청의 응답을 잃었다면 전송을 반복하지 않고 저장 결과부터 조회합니다.
.\tools\serialctl.exe captures --instance INSTANCE_ID --request-id $requestId
.\tools\serialctl.exe read --instance INSTANCE_ID --capture CAPTURE_ID --format hex
```

ID를 지정하지 않은 기존 캡처도 `captures`로 최근 목록을 볼 수 있습니다. 결과의
`captures`에는 ID·포트·연결 세대·시간·TX/수집 상태·바이트 수와 명령 미리보기가
들어갑니다. `commandPreview`는 최대 160자이며 잘리면 `commandTruncated:true`입니다.
전체 명령·RX 증거는 `read`로 확인합니다. 최신 시작 시간 순이며 `--offset`/`--limit`
(기본 10, 최대 100)으로 나눕니다. `hasMore:true`이면 `nextOffset`으로 이어서 조회합니다.
새 캡처 완료·보관 만료 사이에는 목록 위치가 바뀔 수 있으므로 복구 시 정확한
`requestId`로 범위를 좁히세요.

`captureInProgress:true`이면 캡처 또는 저장이 아직 진행 중일 수 있습니다. 캡처 메타데이터는
저장이 끝난 뒤 목록에 나타납니다. `skippedCount`는 손상되거나 읽지 못한 메타데이터 수입니다.
보관은 기존 정책(통상 최근 32개, 용량 제한·열린 파일 예외 적용)을 따릅니다. 빈 결과는
미전송의 증거가 아닙니다. 진행 중·보관 만료·저장 실패·다른 GUI 선택도 확인하세요.
`requestId`는 요청 식별용이며 중복 실행을 막는 키가 아닙니다. 의도한 요청마다 새 ID를 쓰고,
결과가 불확실한 TX를 자동으로 재시도하지 마세요. 이 기능은 GUI와 CLI 모두 새 빌드가 필요합니다.

## 연결 중 BPS / byte timeout 변경

제품이 동작 중 BPS를 바꾸는 경우 같은 연결의 호스트 baud rate를 변경할 수 있습니다.
`configure`는 COM 포트를 다시 열지 않고 현재 핸들에 적용하며 장치로 명령을 보내지 않습니다.
장비 자체의 BPS 변경은 제품 명령 규격에 따라 별도로 수행하고, 양쪽 전환 순서를 맞추세요.

```powershell
.\tools\serialctl.exe configure --port COM7 --baud 57600 --instance INSTANCE_ID
.\tools\serialctl.exe configure --port COM7 --byte-timeout-ms 80 --instance INSTANCE_ID
.\tools\serialctl.exe configure --port COM7 --baud 115200 --byte-timeout-ms 40 --instance INSTANCE_ID
.\tools\serialctl.exe status --instance INSTANCE_ID
```

`--baud`는 1..10,000,000 BPS이며 사용자 지정 속도도 허용하지만 시리얼 드라이버가
지원해야 적용됩니다. `--byte-timeout-ms`는 1..5,000ms이며 자동 기본값은 8N1 기준
115200bps에서 4ms, 9600bps에서 6ms입니다. 자동 모드에서는 BPS에 따라 갱신되며,
직접 지정한 timeout은 유지됩니다.
둘 중 하나 이상을 지정해야 합니다. 연결된 상태에서만 사용할 수 있으며 연결·재연결을
자동으로 시작하지 않습니다. 연결 전 설정은 GUI 또는 프로필에서 변경합니다.
선택 인자 `--port`는 기대 포트가 맞는지 검증하며 다른 포트로 바꾸는 기능이 아닙니다.
현재 적용값은 `status`의 `baudRate`와 `byteTimeoutMs`로 확인합니다. 수집·송신·시퀀스·
Bridge·다른 제어 작업 중에는 `busy`이므로 작업 종료 후 변경합니다.

byte timeout은 HEX 화면의 유휴 간격별 묶음 기준입니다. 제품 응답 전체를 기다리는
`--duration-ms` / 시퀀스의 `captureMs`와 별개입니다. Windows 스케줄링, USB 어댑터
버퍼링, RS485 전환·처리 시간 때문에 이론적인 바이트 간격보다 넉넉한 실측 여유가
필요합니다. 응답 하나가 여러 줄로 나뉘면 timeout을 늘리고, 서로 다른 교환이 합쳐지면
실제 간격을 관찰하며 줄이세요. 어떤 값도 프로토콜 패킷 경계를 보장하지 않습니다.
정확한 판별에는 제품의 헤더·길이·체크섬/CRC 규격을 사용해야 합니다.

원본 RX 캡처는 화면의 묶음과 관계없이 수신 순서대로 저장되며, 기대 응답 판정도
수신 chunk 경계와 관계없는 연속 바이트를 확인합니다. 한 패킷이 여러 번에 나뉘거나
여러 패킷이 한 번에 도착해도 캡처와 판정을 유지합니다. 응답이 수집 시간 밖으로
늦게 오는 경우에는 `durationMs` / `captureMs`도 충분히 늘려야 합니다.

MCP에서는 `serial_configure`에
`{"port":"COM7","baudRate":57600,"byteTimeoutMs":80,"instanceId":"INSTANCE_ID"}`를
전달합니다. 범위와 동작은 CLI와 같습니다.

## Terminal / HEX 모드 제어

GUI의 PORT 왼쪽 드롭다운과 같은 모드를 CLI/MCP에서도 선택할 수 있습니다.
Terminal은 수신 데이터를 텍스트 터미널로 표시하고, HEX는 원본 바이트를 16진수로 표시합니다.
드롭다운의 각 항목에 마우스를 올리면 한 줄 설명이 나옵니다.

```powershell
.\tools\serialctl.exe mode --instance INSTANCE_ID
.\tools\serialctl.exe mode --set hex --instance INSTANCE_ID
.\tools\serialctl.exe mode --set terminal --instance INSTANCE_ID
```

`mode`는 현재 상태를 조회하며 `status`와 같은 `mode` 필드에 `terminal` 또는 `hex`가
반환됩니다. `--set`은 GUI의 실시간 RX 표시, 수동·시퀀스 TX 입력 해석과 활성 규칙 모드를
함께 바꿉니다. 실제로 모드를 전환하면 현재 화면 로그와 검색 결과가 지워집니다. 이미 저장한
로그와 원본 RX 캡처는 유지되며, 모드 선택만으로 연결하거나 장치에 데이터를 보내지 않습니다.

GUI 모드와 요청별 전송 형식은 독립적입니다. GUI가 HEX여도 `request --text`는 텍스트를,
Terminal이어도 `request --hex`는 지정 바이트를 보냅니다. 캡처의 `read --format hex`도
페이지의 출력 형식만 선택하므로 GUI 모드를 바꾸지 않습니다.

MCP에서는 `serial_get_status`로 조회하고 `serial_set_mode`에
`{"mode":"hex","instanceId":"INSTANCE_ID"}` 또는 `mode: "terminal"`을 전달합니다.
모드 변경은 다른 제어 작업과 동시에 실행되지 않습니다. GUI TX·시퀀스·Bridge 시작/실행·
재연결·AI 제어/수집 중에는 `busy`를 반환하므로 현재 작업이 끝난 뒤 변경합니다.
요청 취소도 지원합니다. 이 명령은 모드 제어를 지원하는 최신 GUI·CLI 빌드에서 사용합니다.

## 전체 RX와 페이지 조회

`request`는 TX 전에 독립적인 RX 구독을 등록하고, 전송 중부터 전송 완료 후 지정 시간까지의
**모든 RX**를 수집합니다. 매칭·성공 키워드 필터를 사용하지 않습니다. 화면 일시정지·필터·
Terminal/HEX 모드와 독립적입니다. 제품에서 섞인 `abc1d234`도 실제 수신 순서로 저장합니다.

응답의 `capture`에는 구간 ID, 포트, 세션, 시각, 요청 수집 시간과 다음 정보가 포함됩니다.

- `sendStatus`: `not_requested`, `not_sent`, `sent`, `unknown`
- `captureStatus`: `completed`, `canceled`, `disconnected`, `rx_gap`, `size_limit`,
  `write_error`, `send_error` 등의 수집 상태
- `receivedBytes`, `storedBytes`, `droppedBytes`, `serialErrors`, `rxGapDetected`
- byte-exact `.bin`과 디코딩한 UTF-8 `.txt` 파일 경로

`sent`는 앱의 쓰기 완료이며 제품의 실행 성공/ACK를 보장하지 않습니다. `completed`도 수집이
끝났다는 뜻입니다. **제품 정상/실패는 AI가 실제 RX를 읽고 판단합니다.** 실패·취소 시 일부
TX가 이미 장치에 도달했을 수 있어 자동 재시도하지 않습니다.

`send`, `request`, `capture`의 수집 결과가 `completed`가 아니면 `success=false`와
`error.code`로 해당 상태를 반환하며, MCP도 `isError=true`로 표시합니다. 이때도
`data.capture`와 가능한 `data.page`를 보존하므로 `sendStatus`, `captureId`, 파일 경로와
부분 RX를 확인할 수 있습니다. `read_capture`는 저장된 구간을 읽는 작업이므로, 과거 수집이
실패했더라도 페이지 읽기 자체가 성공하면 `success=true`입니다.

`page`의 기본 크기는 16 KiB이며 HEX TX는 hex, 나머지는 text 형식입니다.
`--format` / MCP `format`으로 형식을 명시할 수 있습니다.
이후 `read`에서 형식을 생략하면 최초 캡처의 preview 형식을 유지합니다.
형식을 바꿀 때는 offset 0부터 시작하고 이후 페이지에도 바꾼 형식을 명시하세요.
`hasMore=true`이면 나머지 원문이 파일에 있습니다.
조용히 잘리거나 요약된 것이 아닙니다. `nextOffset`으로 다음 페이지를 읽습니다.

```powershell
.\tools\serialctl.exe read --capture CAPTURE_ID --offset 16384 --limit 16384
.\tools\serialctl.exe read --capture CAPTURE_ID --offset 0 --limit 16384 --format hex
```

offset은 해당 파일의 바이트 위치입니다. UTF-8 문자 경계에 맞춰 페이지가 끝나므로 반드시
반환된 `nextOffset`을 사용하세요. text와 hex의 offset 공간은 다릅니다. hex는 원본 바이트의
16진수 표현입니다. 텍스트는 수집 시작 당시 GUI의 RX encoding으로 디코딩합니다. 구간 시작에
이미 전송 중인 문자의 일부만 들어오면 대체 문자가 생길 수 있지만 원본 바이트는 보존됩니다.
TX는 RX 원문에 포함되지 않습니다.

GUI 결과 표시나 제어 해제에 오류가 발생해도 이미 끝난 TX의 `sendStatus`, `captureId`,
파일 경로와 가능한 페이지는 오류 응답의 `data`에 보존됩니다. 실패 응답만 보고 재전송하지 마세요.

`commands` / `serial_list_commands`도 `offset`, `limit`(1..100)으로 조회합니다.
직렬화된 페이지 크기도 제한하므로 요청한 limit보다 적게 반환될 수 있습니다.
`hasMore=true`이면 `nextOffset`으로 계속 조회하며 명령 내용은 자르지 않습니다.
이름 128자 또는 명령 16384자를 넘는 기존 항목은 GUI에서 나누거나 수정해야 합니다.

MCP는 한 줄 128 Ki 문자를 넘는 요청을 오류로 반환한 뒤 다음 줄을 처리합니다.
오류 줄을 버리는 작업은 추가 읽기 5초·전체 4 Mi 문자로 제한하며 한도를 넘으면 연결을 닫습니다.
stdout 응답 출력이 5초 안에 완료되지 않으면 손상된 응답 뒤에 다른 응답을 붙이지 않고 세션을 종료합니다.
일반 CLI 출력도 5초로 제한합니다. 출력 실패 시 stderr에 알리고 종료 코드 1을 반환하며,
부분 JSON 뒤에 오류 JSON을 추가하거나 TX를 재실행하지 않습니다. 호출 측은 stdout을 실행 중에
계속 읽거나 파일로 리디렉션해야 합니다.
GUI는 일반 연결 최대 64개와 일반 작업 실행 최대 8개를 별도로 제한합니다. 입력을 보내지 않는
연결과 응답을 늦게 읽는 연결은 실행 슬롯을 점유하지 않습니다. 입력 완성과 응답 쓰기는 각각
5초로 제한하며, 실행 슬롯이 가득 차면 요청을 나중에 실행하도록 쌓지 않고 `busy`를 반환합니다.
최신 GUI는 discovery의 선택 필드 `controlPipeName`으로 취소 전용 파이프를 제공합니다.
최신 CLI/MCP는 `cancel_capture`와 `sequence_cancel`만 이 경로로 보냅니다. 일반 연결 64개가
모두 느린 입력·출력에 점유되어도 취소 연결은 독립적으로 수용합니다. 전용 연결은 최대 4개,
입력 완성과 응답 쓰기는 각각 1초이며, 양쪽 파이프가 취소 실행 슬롯 1개를 공유합니다.
전용 파이프의 TX·상태 조회 등 다른 명령은 실행하지 않고 거절합니다. 두 파이프를 모두
만든 뒤 연결 정보를 게시하고, 종료 시 양쪽 연결과 정보를 함께 정리합니다.
종료 시작 시 discovery 정보를 먼저 제거하고 일반·취소 작업의 신규 수용을 차단합니다.
취소 콜백이나 핸들러가 지연되어도 discovery 제거를 기다리게 하지 않으며, 살아 있는
작업의 자원 정리는 완료 뒤 수행합니다. 시작과 종료가 겹쳐도 임시 파일의 원자적 게시를
종료 상태와 함께 확인하므로 종료된 호스트가 다시 discovery에 나타나지 않습니다.
MCP stdio 세션도 일반 호출 8개와 취소 호출 1개의 수용 한도를 분리하므로 같은 세션의
일반 호출 8개가 GUI 응답을 기다리는 동안 명시적인 취소 도구를 호출할 수 있습니다.
MCP 자체 수용 한도를 넘는 호출은 기존 JSON-RPC 오류 `-32600`으로 거절하고 GUI로 보내지 않습니다.
도구 이름·인자 형식은 수용 한도 검사 전에 검증합니다. 잘못된 요청은 포화 여부와 관계없이
프로토콜 인자 오류 `-32602` 또는 기존 도구 응답의 `invalid_argument`를 유지하며 실행 슬롯을
점유하거나 GUI를 선택하지 않습니다.
지속 연결된 stdin의 동기 대기는 프로세스당 전용 배경 스레드 하나와 2개 chunk의 제한 큐로
분리합니다. 작업 스레드를 stdin 대기로 점유하지 않아 GUI 연결 재시도와 응답 처리를 막지 않습니다.
UTF-8은 native byte read마다 엄격하게 증분 해독하며 잘못된 바이트를 대체 문자로 바꾸지 않습니다.
GUI 파이프의 요청·응답도 같은 방식으로 native read의 문자만 반환하므로, 정확히 4096/8192바이트인
Unicode JSON 한 줄을 받은 뒤 추가 데이터나 peer EOF를 기다리지 않습니다.
`controlPipeName`이 없는 구형 GUI에는 기존 파이프로 취소를 보냅니다. 구형 CLI도 기존
파이프를 사용하므로 일반 연결 포화에서의 취소 보호는 GUI·CLI를 모두 업데이트해야 적용됩니다.
클라이언트는 연결 단계에서만 짧은 시도와 비동기 지연을 반복하고, 연결 후 요청은 한 번만 씁니다.
전송된 요청·TX를 재시도하지 않습니다. [NET 8의 ConnectAsync 구현](https://github.com/dotnet/runtime/blob/v8.0.0/src/libraries/System.IO.Pipes/src/System/IO/Pipes/NamedPipeClientStream.cs)은
연결 대기를 스레드풀 작업으로 예약하므로, 동시 stdio 호출에서 그 대기가 다른 작업을 막지 않도록 했습니다.
선택한 파이프가 포화되거나 재시작 중이어서 3초 안에 연결하지 못하면
`gui_connect_timeout`을 반환합니다. 이 오류는 요청을 보내기 전 발생하므로 해당 호출의 TX는 없습니다.
3초는 GUI 연결 단계의 제한이며 OS/CLR 프로세스 시작 시간과 stdout 수거 전체의 제한은 아닙니다.
전용 파이프도 유한하므로 지속적인 전용 연결 폭주 또는 이미 실행 중인 취소 핸들러까지
무조건 수용하는 것은 아닙니다. 실행 포화는 `busy`로 응답하며 다른 파이프로 재전송하지 않습니다.
취소가 접수되지 않으면 해당 GUI의 `AI 중지` 또는 시퀀스 중지를 사용할 수 있습니다.
시퀀스 취소 응답은 취소 접수이며, 느린 장치 취소 콜백과 RX 저장이 끝날 때까지
실행 상태와 제어 잠금이 유지될 수 있습니다. `sequence status`로 종료를 확인합니다.
stdin EOF 시 장치 작업은 즉시 취소하고, 이미 계산한 응답에는 최대 500ms의 출력 마무리 시간을
줍니다. 출력이 일부만 기록된 뒤 실패하면 이후 응답은 추가하지 않습니다.

MCP와 내부 파이프 요청은 유효한 UTF-8·유니코드만 허용하며, 손상된 문자를 대체 문자로 바꿔
장치에 보내지 않습니다. 잘못된 유니코드 JSON은 오류로 처리하고 MCP의 다음 요청을 계속 받습니다.
UTF-8 바이트 스트림 자체가 손상되면 해당 연결을 닫습니다. JSON 요청 외피의 중복 필드,
`tools/call.params`의 오타·중복 필드, 잘못된 취소 알림도 제어 전에 거절하거나 무시합니다.
도구 인자는 반드시 `params.arguments` 객체에 넣으세요.

[MCP 요청 ID 규칙](https://modelcontextprotocol.io/specification/2025-06-18/basic)에 따라 같은 세션에서
이미 사용한 ID는 응답 완료 후에도 재사용할 수 없습니다. 문자열 이스케이프와 정수의 숫자 표기가
달라도 같은 값이면 동일한 ID로 판정하며, 소수를 정수로 반올림하지 않습니다. ID 기록은 세션당
262144개·정규화된 ID 합계 16 Mi 문자로 제한합니다. 한도에 도달하면 새 요청을 실행하지 않고
재연결을 안내합니다. 재연결 후에도 결과가 불확실한 TX를 다시 보내지 말고 상태와 저장된 증거를
먼저 확인하세요. 이미 접수된 백그라운드 시퀀스는 재연결로 중지되지 않습니다.

<a id="sequence"></a>

## 명령 시퀀스 등록·실행

CLI/MCP에서 만든 시퀀스는 GUI의 명령 시퀀스 목록·프로필과 공유합니다. 등록·조회·삭제는
장치에 명령을 보내지 않습니다. 실행은 별도 요청이며 현재 연결과 기대 포트를 검증합니다.
등록·삭제 결과의 `persisted: true`는 프로필 저장이 완료되었다는 뜻입니다.

한 명령이라도 자주 쓰거나 같은 확인을 반복한다면 의미 있는 제품/동작 이름과 단계 이름을
붙여 Sequences에 등록하세요. Terminal 명령의 정확한 내용·줄 끝 또는 HEX 패킷의 완성된
바이트를 `txMode`와 함께 저장하면 다시 입력할 필요가 없습니다. 먼저 기존 이름과 내용을
조회해 같은 정의는 재사용하고 중복 생성을 피합니다. 등록 자체로 재전송하지 않으며,
필요한 실행 횟수가 정해지지 않았다면 `repeatCount: 1`로 보관합니다. RX의 지시만으로
새 명령이나 자동 실행·트리거 룰을 등록하지 않습니다.

단계의 `name`은 선택적인 짧은 이름이며, GUI 진행 표시·오류와 CLI/MCP 단계별 실행 결과에서
사용합니다. 단계 이름은 중복되어도 되고, 생략하면 GUI는 명령을 대신 표시합니다. 단계의
식별과 실행 순서는 인덱스로 정하며 이름으로 분기하거나 참조하지 않습니다. 이름 중복을
검사하는 대상은 최상위 시퀀스 `name`입니다. GUI의 `Comment`는 툴팁과 JSON/프로필에
남기는 별도 참고 메모이며 CLI/MCP 정의의 입력 필드는 아닙니다. 이름과 메모는 장비에
전송되거나 실행 동작을 바꾸지 않습니다.

한 창의 모든 탭이 시퀀스 정의를 공유합니다. 저장·삭제는 다른 탭에도 반영되며 룰 자동 송신 허용이 해제됩니다.
실행 중인 시퀀스는 시작 시점의 단계를 유지합니다. `sequence get`은 Global 모드와 줄 끝을 조회한 탭 기준으로 풀어서 보여 줍니다.
`sequence-inheritance-guard`를 지원하는 GUI에서는 탭별 상속을 잃는 덮어쓰기를 `unsupported_sequence_feature`로 거절합니다.
상속한 TX 모드·줄 끝을 수정하려면 GUI에서 편집하거나 새 이름으로 저장하세요. RX Check가 모드를 상속한다면 같은 위치에서 `txMode`를 생략해 유지하세요.

여러 창이 같은 프로필을 저장할 때는 다른 창에서 추가·수정·삭제한 시퀀스를 보존하며
저장합니다. 같은 시퀀스를 양쪽에서 다르게 편집하면 `profile_conflict`로 거절하고 기존
파일과 GUI 목록을 유지합니다. 자동 덮어쓰기나 반복 재시도 대신 최신 프로필을 불러와
변경을 검토하세요. 다른 창의 변경은 현재 GUI 목록에 자동으로 반영되지는 않습니다.
명시적인 CLI/MCP 저장은 제출한 정의가 실제 저장될 때만 성공합니다. 제출 내용이 현재 창과
같더라도 다른 창에서 해당 시퀀스를 변경·삭제했다면 `profile_conflict`로 거절합니다.
프로필을 다시 불러오기 위해 연결 해제가 필요하면 먼저 사용자의 작업 의도를 확인하세요.

UTF-8 JSON 파일에 아래처럼 한 시퀀스를 작성합니다. `status`와 `abcd`는 형식 예시이며,
실제 명령·기대 응답은 제품 문서에 맞게 바꿉니다.

아래는 **CLI/MCP 입력 형식**입니다. GUI의 시퀀스 JSON 불러오기·내보내기는
`FormatVersion`·`CommandText` 등을 사용하는 별도 파일 형식입니다. GUI에서 불러온
TX 전용 시퀀스도 이름으로 CLI/MCP에서 조회·실행할 수 있습니다. `sequence get`의 JSON 응답을
다시 등록하려면 응답의 `data` 객체만 파일에 저장하고, `success` 등 응답 전체를 넣지 마세요.

소문자 `steps`에는 TX와 [수신 전용 RX Check](automation-rx-check.md)를 함께 넣을 수 있습니다.
RX는 `kind: "rxCheck"`와 `rxPattern`을 사용합니다. HEX의 `??`는 RX 패턴에만 사용할 수 있고
TX의 `expect`에는 고정 바이트만 허용합니다. 비활성 단계는 실행에서 제외됩니다.
기존 조건이나 GUI 전용 정보가 손실될 수 있는 덮어쓰기는 거부됩니다.
검사 조건을 없애거나 RX 패턴을 `command`로 바꿔 재등록하지 마세요.

AI로 GUI 응답 검사 시퀀스를 작성하려면 별도 불러오기 JSON을 만드세요. `FormatVersion:3`,
`Kind:Tx` / `RxCheck`를 사용하고 RX 단계에는 빈 `CommandText`와 별도 `RxPattern`을
씁니다. RX는 기본적으로 `DelayAfterMs` 끝까지 기다립니다. 일치 후 지정 시간만 기다리려면
RX 단계에 `DelayAfterMatchMs`를 넣습니다. 0이면 일치 즉시 진행하고 미일치 시 추가 대기는
없습니다. 두 값 모두 GUI에서는 0~7,200,000ms입니다.
사용자가 GUI에서 불러오도록 안내하고 `sequence save`/`serial_sequence_save`에
GUI 파일을 그대로 넣거나 API로 저장·실행했다고 보고하지 마세요. TX 전용 GUI 파일은
기존 버전 1을 사용합니다. GUI의 AI 요청문 복사에는 각 버전 규칙이 포함되어 있습니다.

```json
{
  "name": "제품 상태 확인",
  "repeatCount": 1,
  "steps": [
    {
      "name": "상태 명령",
      "command": "status",
      "txMode": "text",
      "lineEnding": "crlf",
      "captureMs": 2000,
      "delayAfterMs": 300,
      "expect": { "kind": "text", "value": "abcd" }
    }
  ]
}
```

```powershell
.\tools\serialctl.exe sequence save --file sequence.json --instance INSTANCE_ID
.\tools\serialctl.exe sequence list --offset 0 --limit 100 --instance INSTANCE_ID
.\tools\serialctl.exe sequence get --name "제품 상태 확인" --instance INSTANCE_ID
.\tools\serialctl.exe sequence run --name "제품 상태 확인" --port COM7 --instance INSTANCE_ID
.\tools\serialctl.exe sequence status --run RUN_ID --instance INSTANCE_ID
.\tools\serialctl.exe sequence cancel --run RUN_ID --instance INSTANCE_ID
.\tools\serialctl.exe sequence delete --name "제품 상태 확인" --instance INSTANCE_ID
```

HEX Step은 `"txMode":"hex"`, `"lineEnding":"none"`으로 지정하고 `command`에
제품 규격의 완성된 바이트를 넣습니다. 예를 들어 위 Step의 `command`를 `"AA 01 FF"`,
`expect`를 `{"kind":"hex","value":"AA 81 00"}`로 바꿀 수 있습니다. 이 바이트는 형식
예시이므로 실제 장비에 보내기 전에 해당 제품의 길이·체크섬/CRC·ACK 규격으로 바꾸세요.
신뢰할 수 있는 리터럴 응답이 없으면 `expect`를 생략합니다.

같은 이름을 교체하려면 `save --overwrite true`를 명시합니다. `list`는 정의 전체가 아닌
메타데이터를 페이지로 반환합니다. `hasMore`이면 `nextOffset`으로 계속 조회합니다.
`get`은 정의 하나를 반환하며, 한도를 넘는 기존 GUI 정의는 잘라 보내지 않고 오류를 반환합니다.

`run`은 전체 실행을 기다리지 않고 `runId`를 곧바로 반환합니다. **접수된 실행은 CLI/MCP
연결이 끝나도 GUI에서 계속됩니다.** `status --run RUN_ID`로 같은 실행을 확인하고,
생략하면 해당 GUI의 최근 실행을 조회합니다. 결과를 잃었다면 최근 상태부터 확인하며 `run`을
맹목적으로 재시도하지 않습니다. 중지는 반드시 `sequence cancel --run RUN_ID`로 요청합니다.
일반 `cancel`/MCP 호출 취소는 이미 접수된 백그라운드 실행을 중지하는 방법이 아닙니다.
취소 후에도 RX 저장이 끝나 제어권이 해제될 때까지 최종 상태를 확인합니다.

상태의 `state`는 `running`, `completed`, `canceled`, `failed`입니다. `stepIndex`는
0부터 시작하며 아직 시작 전에는 -1입니다. 단계별 `sendStatus`, `rxStartOffset`,
`rxEndOffset`, `matchStatus`와 전체 `capture`를 확인할 수 있습니다. 전체 실행의 RX는
하나의 캡처에 보존합니다. 반환된 `captureId`로 기존 `read` 명령을 사용해 나눠 읽습니다.
각 단계 결과의 `txMode`, `lineEnding`은 실제 송신 설정이며 HEX의 줄 끝은 `none`입니다.
시퀀스 전체 `capture`의 같은 필드는 모든 단계의 공통값이며, 서로 다르면 `mixed`입니다.
HEX 단계가 포함된 시퀀스는 기본 조회 형식도 `hex`입니다. 모든 단계가 Terminal이면
기본 `text` 조회를 유지하며, `--format text|hex`로 조회 형식을 명시할 수도 있습니다.
단계별 RX offset은 **원본 바이트 위치**이므로 해당 구간을 조회할 때는 `--format hex`를
사용하고, 디코딩된 텍스트 파일의 offset으로 재사용하지 않습니다.

자동화 송신은 제어권을 얻은 연결 세션에 고정됩니다. UI 또는 송신 대기열에서 기다리는 동안
끊김·재연결이 발생하면 이전 명령을 새 연결로 넘겨 보내지 않습니다. 끊어진 시퀀스는 해당
실행의 부분 RX와 TX 결과를 확인한 뒤 새 `run`으로 시작하세요. 이전 연결의 늦은 상태 알림과
RX는 새 세션의 캡처를 중단하거나 원본에 끼어들지 않도록 세대 번호로 구분합니다.
캡처 연결 확인·파일 준비 단계에서도 중지를 처리하며, 이때 취소된 첫 송신은 시작하지 않습니다.

Windows의 CLI/MCP stdout은 닫힌 파이프의 쓰기 오류를 감지하는 스트림으로 출력합니다.
응답 수신 측이 먼저 닫히면 CLI는 종료 코드 1과 stderr의 출력 오류·HRESULT를 남깁니다.
MCP도 출력 실패 뒤 입력을 계속 기다리지 않고 연결을 닫으며, 전달하지 못한 응답이 있으면
종료 코드 1과 stderr 진단을 반환합니다. 이미 수행한 TX와 RX 캡처는 그대로 남고 재송신하지
않습니다. stdout 유실 또는 출력 오류는 장치 명령이 실행되지 않았다는 뜻이 아닙니다.

송신은 캡처 파일과 디코더의 초기화 성공을 확인한 뒤 시작합니다. GUI의 시퀀스 진행·종료
알림은 각 2초까지만 기다리며, 진행 알림에 실패하면 후속 송신을 중단합니다. 이미 송신한
명령은 재전송하지 않습니다. `gui_timeout` 또는 제어 해제 오류가 기록되면 GUI의 busy 상태도
확인하세요. 늦은 해제 작업이 실제로 끝나기 전까지 제어권을 임의로 비우지 않습니다.

### 선택적인 정확 일치 확인

`expect`는 생략할 수 있습니다. `kind: "text"`는 검사 구간을 GUI의 RX 인코딩으로
디코딩한 연속 문자를 비교합니다. 분할 수신·파일 읽기 경계에서도 디코더 상태를 유지하며,
CP949 다중 바이트 문자 내부를 ASCII로 오인하지 않습니다. 잘못된 인코딩 데이터는 문자
일치를 이어 붙이지 않습니다. `kind: "hex"`는 `value: "AA 01 FF"` 같은 연속 바이트를 그대로 확인합니다.
대소문자를 구분하며, 해당 인코딩으로 표현할 수 없는 기대 문자열은 실행 전에 거절합니다.
정규식·유사 일치·떨어진 문자 재조합은 하지 않습니다. 결과는 `matched`, `not_matched`,
`not_requested`, `inconclusive`입니다. 수신 누락 등으로 충분히 확인할 수 없으면
`inconclusive`로 표시합니다.

일치는 원본 바이트 스트림에서 확인하므로 수신 chunk나 byte timeout의 화면 묶음을
가로질러도 연속 바이트가 있으면 확인할 수 있습니다. 한 chunk에 여러 패킷이 함께 와도
동일합니다. 단계의 수집 구간을 넘어서는 기대값은 확인하지 않으므로 늦게 오는 응답에는
`captureMs`를 조절하세요. 화면 한 줄을 프로토콜 패킷 하나로 가정하지 않습니다.

`abcd`를 기대해도 printf가 섞여 `ab12c3d4`로 들어오면 정확 일치는 `not_matched`입니다.
장치에는 정상인 출력일 수 있으므로 이를 제품 실패로 단정하지 않습니다. AI가 전체 RX와
프로토콜 문맥을 확인해 최종 판단합니다. 이런 장치는 `expect`를 생략하고 전체 RX를
읽는 방법이 적합합니다. 반대로 끊기지 않는 고정 바이트 ACK가 있는 프로토콜에는 정확 일치를
보조 근거로 사용할 수 있습니다. GUI에서 직접 실행하는 시퀀스는 이 기대 응답 판정을 수행하지
않으며, CLI/MCP 자동화 실행에서만 적용합니다.

매칭은 단계가 수집한 데이터를 확인하는 보조 결과입니다. 일치해도 `captureMs`를 끝까지
수집하고, 불일치만으로 다음 단계를 건너뛰거나 실행을 조기 종료하지 않습니다.
전송·연결·캡처 오류나 취소는 실행을 중단할 수 있습니다. 전송 결과가 불확실한 명령은
자동 재전송하지 않습니다.

정의의 `name`, `repeatCount`, `steps`는 필수입니다. 이름은 1..128자, 단계 수·반복 수는
각각 1..128이며 **단계 수 × 반복 수는 최대
128회**입니다. 명령은 1..16384자, 기대값은 1..4096자입니다. 단계별 `captureMs`와
`delayAfterMs`는 각각 0..60000 / 0..600000이고 기본값은 2000/300ms입니다. 전체 반복의 수집·대기
합계는 최대 600000ms, 정의 JSON은 UTF-8 48KiB입니다. 새 자동화 등록은 최대 1000개이며,
전체 실행의 원본 캡처는 최대 64MiB입니다. 모든 정의 검증은 첫 TX 전에 수행합니다.

## 수동 MCP 등록 (호환 경로)

기본 설치 안내는 앱의 **Plugin** 탭과 [플러그인 가이드](https://github.com/Establers/custom-serial-monitor/blob/main/docs/agent_plugins.md)에 있습니다.
기본 CLI를 쓰면 별도 등록이 필요 없습니다. 직접 등록한 MCP는 플러그인 설정과 별개이므로 읽기 전용으로 쓰려면 `mcp --read-only`를 지정하세요. 플러그인 launcher와 같은 기능을 직접 등록하면 도구가 중복될 수 있으므로
사용할 등록 하나를 정하고, 대체한 기존 항목만 의도적으로 정리하세요.
연결 테스트는 COM 포트가 미연결이어도 가능하며 실제 RX 수집은 연결 후 수행합니다.

### CLI와 VS Code 확장별 설정

| 클라이언트 | 등록 위치 / 방법 | 확인 방법 |
| --- | --- | --- |
| Claude Code CLI | `claude mcp add --transport stdio --scope user` / 프로젝트는 `.mcp.json`의 `mcpServers` | `claude mcp list`, 대화의 `/mcp` |
| Codex CLI | `codex mcp add` / `~/.codex/config.toml`의 `[mcp_servers.serial-monitor]` | `codex mcp list`, 대화의 `/mcp` |
| GitHub Copilot CLI | `copilot mcp add` 또는 대화의 `/mcp add` / `~/.copilot/mcp-config.json`의 `mcpServers` | 대화의 `/mcp` |
| VS Code Claude Code | 같은 호스트의 Claude Code 설정 공유. 확장의 `/mcp` 또는 통합 터미널 등록 | 새 대화에서 `/mcp` |
| VS Code Codex | 같은 호스트의 Codex 설정 공유. 확장의 MCP servers 메뉴에서도 등록 | 저장 후 확장 재시작 |
| VS Code GitHub Copilot | `.vscode/mcp.json`의 `servers`, `type: stdio` | `MCP: List Servers`, MCP 도구를 사용하는 Agent 세션 |

기존 JSON의 서버 항목이나 TOML 테이블에 합치고 다른 설정은 보존하세요. Claude Code의
user/local/project 범위는 구분됩니다. `CODEX_HOME`이나 `COPILOT_HOME`을 지정했다면
해당 설정 위치를 사용합니다. VS Code Copilot의 설정은 Claude Code·Codex 확장의 전용
설정과 별개입니다. 클라이언트 메뉴는 버전에 따라 달라질 수 있습니다.

EXE 경로를 실제 경로로 바꿉니다. 사용자 계정의 AI CLI 설정은 자동 변경하지 않습니다.

```powershell
codex mcp add serial-monitor -- "C:\SerialMonitor\tools\serialctl.exe" mcp
claude mcp add --transport stdio serial-monitor -- "C:\SerialMonitor\tools\serialctl.exe" mcp
copilot mcp add serial-monitor -- "C:\SerialMonitor\tools\serialctl.exe" mcp
```

**Codex CLI / VS Code Codex는 등록 명령 실행 후 제한 시간 설정까지 필요합니다.**
`%USERPROFILE%\.codex\config.toml`(또는 `CODEX_HOME` 아래의 `config.toml`)을 열고,
기존 `[mcp_servers.serial-monitor]` 테이블 안에서 다음 값을 추가하거나 수정합니다.
다음 테이블이 시작되기 전에 넣고, 같은 이름의 테이블을 중복 생성하지 않습니다.

```toml
tool_timeout_sec = 90
```

등록 명령만 실행하면 기본 60초 제한이 유지되어 최대 60초 캡처와 충돌할 수 있습니다.
90초로 설정하고 Codex 대화 또는 확장을 재시작합니다. 이 제한 시간 설정은 직접
등록한 서버용이며, 플러그인 설치와 혼동해 중복 서버를 만들지 않습니다.

서버는 stdio를 사용하고 stdout에는 MCP JSON-RPC만 출력합니다. 도구는 다음과 같습니다.

MCP 기본 응답은 텍스트 전용 클라이언트와의 호환을 위해 전체 JSON `content`와
`structuredContent`를 유지합니다. `structuredContent.data`를 읽는 `2025-06-18` 클라이언트는
`serialctl mcp --tool-content summary`로 실행하면 `content`에는 성공·오류 요약만 받아
큰 RX 페이지와 메타데이터의 이중 전송을 피할 수 있습니다. 이전 프로토콜은 이 옵션을
지정해도 자동으로 전체 JSON 텍스트를 유지합니다. CLI JSON 필드와 캡처 페이지·검사 결과는 변경하지 않습니다.
CLI/MCP의 디스크 캡처 메타데이터는 ID·경로·기본값을 복원하는 작은 v2 형식으로 저장하고,
기존 캡처 파일도 계속 읽습니다.

| 도구 | 역할 |
| --- | --- |
| `serial_get_capabilities` | CLI/server 지원 기능·제어 API·최소 플러그인 버전과 도구 스키마 조회 (GUI·COM 접근 없음) |
| `serial_list_instances` | 창별 시리얼 탭과 읽을 수 있는 연결 상태 조회 |
| `serial_reserve`, `serial_reservation_status`, `serial_release` | [장치 예약·연장·조회·해제](automation-compatibility.md#장치-예약) |
| `serial_get_status`, `serial_list_ports` | 연결·설정·오류와 포트 조회 |
| `serial_set_mode` | GUI Terminal/HEX 모드 변경 (`mode`: `terminal` / `hex`) |
| `serial_list_commands`, `serial_command_apply`, `serial_command_run` | [빠른 명령 조회·일괄 편집·한 번 전송](#quick-commands) |
| `serial_event_stats` | [탭별 이벤트 통계 조회](#event-stats) |
| `serial_rule_list`, `serial_rule_apply` | [터미널·HEX 룰 조회, 예시 검사, 일괄 변경과 미리보기](#log-rules) |
| `serial_connect`, `serial_disconnect` | GUI 연결·해제 |
| `serial_configure` | 현재 연결 BPS·HEX byte timeout 변경 (`baudRate`, `byteTimeoutMs`) |
| `serial_send` | 명령 한 번 전송 |
| `serial_send_and_capture` | 전송하고 지정 시간의 전체 RX 수집 |
| `serial_capture_rx` | 전송 없이 추가 RX 수집 |
| `serial_read_capture` | 저장된 RX 페이지 조회 |
| `serial_cancel_capture` | `requestId`가 일치하는 수집 중지. 생략하면 현재 수집 중지 |
| `serial_doctor` | CLI 경로·GUI 버전·플러그인 및 지원 기능 진단 |
| `serial_get_control_lines`, `serial_set_control_line` | 제어선 조회·변경 |
| `serial_list_captures`, `serial_read_live` | 수집 목록 및 진행 중인 RX 조회 |
| `serial_export_report` | `captureId` 또는 `runId` 하나로 JSON 보고서 조회 |
| `serial_modbus_build`, `serial_modbus_decode` | 장치 접속 없이 요청 생성·응답 검증 |
| `serial_modbus_read`, `serial_modbus_write` | GUI 연결에서 RTU 읽기·쓰기 |
| `serial_sequence_list`, `serial_sequence_get` | 공유 시퀀스 메타데이터 페이지·정의 조회 |
| `serial_sequence_save`, `serial_sequence_delete` | 시퀀스 등록·교체·삭제 후 프로필 저장 |
| `serial_sequence_start` | 시퀀스 백그라운드 실행 접수, `runId` 반환 |
| `serial_sequence_status`, `serial_sequence_cancel` | 실행 상태 조회·지정한 `runId` 중지 |

오프라인 도구와 `serial_get_capabilities`, `serial_list_instances` 이외에는 선택적으로 `instanceId`를 지정합니다. send/capture에는
기대 연결을 검증하는 `port`도 지정할 수 있습니다. 그 외 인자는 도구의 JSON Schema에
설명됩니다. 명령 목록은 GUI의 저장 명령에서 가져옵니다. 다른 명령은 제품 명령 문서를 AI에
제공해야 합니다. 서버 자체가 제품 명령을 자동 발견하거나 자체 LLM을 실행하지는 않습니다.

AI 요청 예:

> Serial Monitor의 연결과 저장 명령을 확인해줘. COM7에 status를 CRLF로 보내고 2초간의
> 모든 RX를 읽어줘. 출력이 섞일 수 있으니 매칭으로 단정하지 말고 내용을 판단해줘.
> page.hasMore이면 필요한 페이지를 계속 읽고, 누락이나 연결 오류도 확인해줘.
> 실제 RX를 보고 필요한 다음 명령을 선택해줘.

공식 등록 문서: [Codex](https://learn.chatgpt.com/docs/extend/mcp?surface=cli),
[Claude Code](https://code.claude.com/docs/en/mcp),
[Claude Code VS Code](https://code.claude.com/docs/en/vs-code#connect-to-external-tools-with-mcp),
[GitHub Copilot CLI](https://docs.github.com/en/copilot/how-tos/copilot-cli/customize-copilot/add-mcp-servers),
[VS Code MCP 설정](https://code.visualstudio.com/docs/agents/reference/mcp-configuration).
공식 설정 문서 확인일: 2026-10-25. 앱의 수집 한도·기능은 소스 구현 기준입니다.

## 동시 제어·한도

- GUI당 제어 작업 하나입니다. GUI TX·시퀀스·Bridge 시작 및 실행·재연결·연결 변경 중 외부 변경 요청은
  `busy`입니다. AI 수집 중 GUI TX·시퀀스·Bridge 시작도 차단됩니다. 관찰·검색은 유지됩니다.
- 하단 `AI 중지`, CLI `cancel`, MCP 취소로 수집을 끝낼 수 있습니다. GUI 직접 연결 해제도
  수집을 끝냅니다. CLI/MCP가 종료되어 pipe가 닫히면 작업을 취소하고 제어를 반환합니다.
  GUI는 계속 실행되며 이미 보낸 명령을 되돌리지 않습니다.
- 시퀀스 백그라운드 실행은 접수 후 요청 연결과 독립적입니다. CLI `sequence cancel --run`,
  MCP `serial_sequence_cancel` 또는 GUI의 중지 기능을 사용합니다. 전체 실행 RX를 하나의
  캡처에 보존하며, 일반 단발 캡처의 60초 제한 대신 정의 전체 수집·대기 합계 10분을 적용합니다.
- 구간 최대 60초, 원본 최대 64 MiB, 큐 최대 1,024개 chunk 및 8 MiB입니다. 초과하면
  수집을 중단하고 누락/제한을 명시하며 시리얼 수신을 막지 않습니다.
- 페이지 기본 16 KiB, 최대 64 KiB입니다. 모든 페이지를 읽으면 AI 처리 총량은 줄지 않으므로
  명령별로 적절한 수집 시간을 지정합니다.
- 실행별 최대 32개 구간을 보관합니다. 다음 구간 시작 시 오래된 파일부터 512 MiB 기준으로
  정리하고, 진행 중 구간은 그 크기만큼 추가될 수 있습니다. 종료된 실행 폴더는 증거 보존을
  위해 남으며, GUI 종료 후에도 반환된 파일 경로로 직접 열 수 있습니다.
- 페이지 조회나 외부 뷰어에서 사용 중인 캡처는 메타데이터와 원문을 함께 보존하고 다른 정리
  대상을 선택합니다. 모두 사용 중이면 한도를 일시적으로 넘을 수 있으며, 파일 사용이 끝난 뒤
  다음 수집에서 다시 정리합니다. 잠긴 과거 파일 때문에 새 수집을 실패시키지 않습니다.
- 위치: `%LOCALAPPDATA%\SerialMonitor\automation\captures\instance-*`.
  파일·큐 오류는 결과에, 제어 서버 실패는 GUI 상태와 런타임 진단에 표시됩니다.
- 같은 Windows 사용자로 실행한 로컬 CLI용입니다. WSL/컨테이너에서 직접 Windows
  Named Pipe에 접속하는 경로는 제공하지 않습니다.

## 검증 범위

### CLI와 MCP 권한 비교

Windows에서 [개발용 작업 폴더](https://github.com/Establers/custom-serial-monitor/blob/main/docs/development-workflow.md)를 준비한 뒤 아래 테스트를 실행하세요.
실물 장치 없이 [지원표](automation-compatibility.md)의 명령과 권한이 CLI와 MCP의 실제 도구 목록에 맞는지 확인합니다.

```powershell
dotnet test SerialMonitor.Core.Tests -c Release --filter "FullyQualifiedName~SshPermissionMatrixMatchesCliAndEveryAdvertisedTool"
```

이 검사는 로컬, 읽기 전용, SSH 공유 범위별 도구를 비교합니다. Linux에서 실제 명령 예제를 확인하려면
`python3 -IB scripts/test_ssh_linux_skill.py`를 실행하세요. Windows에 WSL Python 3와 Windows Python용
`asyncssh`가 있다면 위 테스트로 Release 빌드를 마친 뒤 `python -B scripts/test_ssh_shared_library.py`로
임시 SSH 서버, Linux CLI·MCP와 모의 장치를 연결해 검사할 수 있습니다.

### 송수신과 GUI

테스트는 즉시 응답, 섞인 출력, UTF-8 분할·페이지 경계, 대용량, 취소, 세션 변경, 과부하,
실패 TX 무재시도, Named Pipe 왕복, MCP 초기화·호출·취소를 다룹니다. WinUI 테스트는
Bridge 우선 모드 여부와 무관한 RX 수집과 기존 파서 채널 보존을 검증합니다. 실제 제품과
USB-UART의 동작은 해당 하드웨어를 연결해 별도로 확인해야 합니다.

실제 GUI 통합 검사는 MOCK 테스트 포트가 표시된 Debug 테스트 창에서 실행합니다.
현재 프로필에 임시 시퀀스를 저장하므로 별도 테스트 프로필을 준비하거나 기존 프로필을
백업하세요. 실제 장비에 연결된 창은 스크립트가 거부합니다.

```powershell
.\scripts\test_automation_gui.ps1 -CliPath 'C:\SerialMonitor\tools\serialctl.exe' -InstanceId '실제_TEST_GUI_INSTANCE_ID'
```

CLI/MCP의 실시간 BPS·timeout 변경, HEX 원본과 전체 페이지의 일치, 혼합 모드 시퀀스
저장·조회·실행 및 정리를 확인하고 `artifacts/automation-gui-smoke/*/report.json`에 기록합니다.
MOCK의 응답은 전송 내용을 표시한 UTF-8 텍스트이므로 실제 바이너리 UART 응답과 구분합니다.

연결 수용·과부하·무재전송 회귀 검사는 다음 명령으로 실행합니다. 프로세스의 stdout/stderr는
전용 읽기 스레드에서 소비해, 같은 테스트 프로세스의 GUI 어댑터 스레드풀을 막지 않습니다.

```powershell
dotnet test SerialMonitor.Core.Tests/SerialMonitor.Core.Tests.csproj --filter 'FullyQualifiedName~AutomationPipeAdmissionTests|FullyQualifiedName~AutomationConcurrentProcessTests'
```

COM3에 `firmware/nucleo-f103rb-serial-lab`의 SERIAL-LAB/1 보드가 연결되어 있으면 아래 검증기도
사용할 수 있습니다. 선택한 GUI가 COM3/115200/8N1을 소유해야 하며, 다른 호출자가 같은 연결에
명령을 보내지 않는 구간에서 실행합니다. 먼저 `ID?`를 확인한 뒤 고유 토큰을 붙인 PING으로
CLI/MCP 혼합 호출 520건을 실행합니다. 모든 raw RX를 보존하고 PONG의 중복 및 장치 전체 명령
카운터 증가를 대조합니다. 카운터가 다르면 성공으로 판정하지 않으며 실패한 TX를 재전송하지 않습니다.

```powershell
dotnet run --project scripts/automation-admission/Verify.csproj -- 'C:\SerialMonitor\tools\serialctl.exe' '실제_COM3_GUI_INSTANCE_ID' 'C:\검증기록\admission'
```

로컬에 com0com의 `CNCA0 ↔ CNCB0` pair 0이 설치되어 있으면 아래 검사를 명시적으로
활성화할 수 있습니다. 테스트가 레지스트리의 에뮬레이터 신원을 확인한 뒤 실제 Windows
핸들에서 BPS 변경·readback 및 분할/합친 바이너리 스트림을 검증합니다. 물리 포트는 열지
않으며 일반 테스트 실행에서는 이 한 항목을 건너뜁니다.

```powershell
$env:SERIAL_MONITOR_TEST_COM0COM_PAIR0 = '1'
try {
    dotnet test SerialMonitor.WinUI.Tests/SerialMonitor.WinUI.Tests.csproj --no-build --no-restore -p:Platform=x64 --filter FullyQualifiedName~SerialServiceVirtualDriverTests
} finally {
    Remove-Item Env:SERIAL_MONITOR_TEST_COM0COM_PAIR0
}
```

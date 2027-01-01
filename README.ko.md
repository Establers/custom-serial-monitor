<div align="center">
  <h1>Serial Monitor</h1>
  <p>UART 로그 수집, 장치 응답 검증, Modbus RTU 분석을 위한 Windows 시리얼 모니터</p>
  <p>
    <a href="https://github.com/Establers/custom-serial-monitor/releases/latest"><img src="https://img.shields.io/github/v/release/Establers/custom-serial-monitor?display_name=tag&style=flat-square" alt="Latest release" /></a>
    <a href="https://github.com/Establers/custom-serial-monitor/actions/workflows/ci.yml"><img src="https://github.com/Establers/custom-serial-monitor/actions/workflows/ci.yml/badge.svg" alt="CI" /></a>
    <img src="https://img.shields.io/badge/Windows-10%20%7C%2011-0078D4?style=flat-square" alt="Windows 10 and 11" />
    <a href="LICENSE"><img src="https://img.shields.io/badge/license-MIT-2ea44f?style=flat-square" alt="MIT License" /></a>
  </p>
  <p>
    <a href="#다운로드">다운로드</a> ·
    <a href="#회사-pc-보안-점검">보안 점검</a> ·
    <a href="#시작하기">시작하기</a> ·
    <a href="#시퀀스와-rx-check">시퀀스</a> ·
    <a href="#modbus-rtu">Modbus RTU</a> ·
    <a href="#ai-plugin-install">AI 플러그인과 스킬</a> ·
    <a href="#cli-mcp">CLI와 MCP</a> ·
    <a href="#개발">개발</a> ·
    <a href="#문서">문서</a>
  </p>
</div>

## 다운로드

Windows 10/11 **x64**에서 실행합니다. 터미널을 표시하려면 Microsoft Edge WebView2 Runtime이 필요합니다.

| 최신 릴리스 | 실행 방법 |
| --- | --- |
| [설치형 · SerialMonitorSetup.exe](https://github.com/Establers/custom-serial-monitor/releases/latest/download/SerialMonitorSetup.exe) | 설치 후 시작 메뉴에서 **Serial Monitor**를 엽니다. |
| [포터블 · SerialMonitorPortable.zip](https://github.com/Establers/custom-serial-monitor/releases/latest/download/SerialMonitorPortable.zip) | 압축을 모두 풀고 폴더 안의 `SerialMonitor.WinUI.exe`를 실행합니다. |

설치 파일에 코드 서명이 없어 SmartScreen 경고가 표시될 수 있습니다. [릴리스 페이지](https://github.com/Establers/custom-serial-monitor/releases/latest)에서 SHA-256 체크섬을 확인하세요.
앱에서는 **About → 업데이트 확인**을 사용하세요.

> [v1.10.0 변경 사항](docs/release_notes_v1.10.0.md)에서 로컬 터미널, 저장 로그 분석과 Modbus 설정 공유 방법을 확인하세요.
>
> Codex에서 v1.9.3을 사용한다면 [릴리즈 페이지](https://github.com/Establers/custom-serial-monitor/releases/tag/v1.9.3)의 `-Codex.zip` 수정본을 사용하세요. 원본 스킬의 긴 안내가 중간에 잘리는 문제를 해결했습니다.

## 회사 PC 보안 점검

**v1.10.0** 설치형과 포터블에는 .NET 11 런타임이 포함됩니다. 사내 배포 전에는 새 파일의 SHA-256을 확인하고 회사 보안 절차에 따라 검사와 승인을 받으세요.
아래 점검 결과는 지원이 종료된 .NET 8을 포함한 **v1.7.5**에만 해당합니다. 해당 버전의 회사 PC 도입은 보류하세요.

| v1.7.5 점검 대상 (2026-12-13) | 결과 |
| --- | --- |
| Microsoft Defender | 소스(`5c3e75e`), 설치 파일, 포터블, 플러그인, 스킬에서 위협 미탐지 |
| 내장 .NET 8.0.27 (Windows x64) | 버전이 일치하는 보안 공지 **높음 16건, 보통 3건**. 앱에서 각 취약점이 실제로 발생하는지는 미확인 |
| WinUI 직접·하위 NuGet 패키지 23개 | 모두 NuGet.org 저장소 서명 검증 통과. RJCP DLL 6개는 이 PC에서 게시자 인증서 신뢰 확인 실패 |
| 설치 파일과 주요 실행 파일 | 게시자 코드 서명 없음. 회사에서 차단하면 실행을 중단하고 보안 담당자에게 문의하세요. |

파일 기록을 꺼도 시퀀스 결과나 자동화 캡처에 장치 데이터가 남을 수 있습니다. 민감한 로그는 승인 없이 AI 도구나 외부 서비스에 전달하지 마세요.
[검사한 파일의 SHA-256, 라이브러리 출처, 보안 공지와 데이터 저장 위치](docs/security-v1.7.5.md)를 확인하세요. 검사 결과는 해당 해시의 파일에만 적용됩니다.

## 시작하기

1. 상단 **포트 선택** 또는 오른쪽 위 **탭 설정**에서 포트, 통신 속도와 `Terminal` 또는 `HEX` 모드를 고릅니다. **통신 형식**을 펼쳐 데이터 비트·패리티·정지 비트·흐름 제어를 맞추고 **적용** 또는 `Enter`를 누릅니다. 인코딩은 하단 **Settings → 송수신 및 연결**에서 변경합니다.
2. 첫 수신부터 기록하려면 **Log → 저장 위치와 파일명**에서 저장 폴더를 지정하고 연결 전에 **로그 저장 및 내보내기 → 로그 저장 시작**을 누릅니다. 앱을 시작하거나 프로필을 불러올 때마다 파일 기록은 꺼집니다.
3. 상단의 포트 이름을 눌러 탭 설정에서 포트를 확인하고 **연결**을 누릅니다. PC가 받은 데이터는 `RX`, 보낸 데이터는 `TX`로 표시됩니다. 연결에 실패하면 [포트 점유 프로그램과 오류 코드](docs/connection-failure-diagnostics.md)를 확인하세요.
4. 기록을 마치려면 **로그 저장 중지**를 누릅니다. 장시간 수집할 때는 하단 **Health**에서 수신 과부하와 기록 오류를 확인하세요.

확인 창에서 `Enter`를 누르면 **삭제·초기화·연결 해제·작업 중지 후 닫기**도 실행됩니다. 취소하려면 `Esc`를 누르세요. 새 탭 설정에서 `Enter`를 누르면 연결 없이 탭만 만듭니다.

**이미 받은 로그가 필요하면** `로그 내보내기...`를 누르세요. 파일 기록을 켜기 전의 데이터도 메모리에 남아 있으면 저장됩니다.
필터로 숨긴 항목도 포함되며, 버튼을 누른 뒤에 들어온 로그는 제외됩니다. [파일 저장·회전·내보내기 안내](docs/logging.md)

**저장한 로그를 다시 보려면** **Log → 로그 저장 및 내보내기 → 저장 로그 분석…**에서 파일을 여세요. 분할 파일을 함께 선택하면 읽기 전용 탭에서 원문과 검색 결과, 프로토콜 패킷을 살펴볼 수 있습니다. `Ctrl+G`로 순번이나 시각을 지정해 이동하세요. [저장 로그 분석 안내](docs/log-reanalysis.md)

## 주요 기능

**여러 COM 포트를 한 창에서 보려면** 상단 **+** 또는 `Ctrl+T`로 포트를 추가하세요. 포트가 아직 없다면 **탭만 만들기**로 시작할 수 있습니다. 탭을 로그 가장자리로 끌면 [최대 4개 그룹으로 분할](docs/serial-tabs.md#한-창에서-로그-나란히-보기)됩니다. `Ctrl+Tab`과 `Ctrl+Shift+Tab`은 현재 그룹의 탭을 순환합니다. 다른 탭을 보는 동안에도 수신, 파일 기록과 시퀀스가 계속됩니다.

**펌웨어를 빌드하면서 UART 출력을 보려면** **+ → 터미널**에서 터미널 종류와 프로젝트 폴더를 고르고 **열기**를 누르세요. 폴더를 비우면 Serial Monitor 실행 파일이 있는 폴더에서 시작합니다. 자주 쓰는 터미널은 **기본 터미널로 사용**을 선택하세요. [터미널 사용법](docs/serial-tabs.md#터미널)

**UART 부팅 로그와 SSH 셸을 함께 보려면** **+ → SSH**에서 장비에 연결하세요. SSH 탭에서 **Log → Start**를 누르면 셸 출력을 별도 파일에 기록합니다. 폴더 아이콘을 눌러 장비와 파일을 주고받거나 권한을 바꿀 수 있습니다. 설정 파일을 더블클릭하면 [원격 텍스트 편집기](docs/ssh-sftp.md#원격-텍스트-편집기)가 열립니다. [SSH 연결, 로그 저장, 빠른 명령과 SFTP 사용법](docs/ssh-sftp.md)

[탭 사용법과 설정 범위](docs/serial-tabs.md)에서 탭 복제, `Ctrl+Shift+T`로 다시 열기, 탭별 입력 기록, 공통 룰·명령·시퀀스와 탭별 룰 체크 상태, 패널을 접고 펼치는 방법, Modbus 설정 복사 방법을 확인하세요.

| 하려는 작업 | 사용 방법 |
| --- | --- |
| 사용법·단축키 찾기 | `Help`의 **도움말 검색**에 `ERROR`, `로그 저장`, `Ctrl+Tab` 등을 입력하세요. 일치하는 항목이 펼쳐지고 화살표가 붙은 탭 이름을 누르면 해당 탭으로 이동합니다. 인터넷 연결은 필요 없습니다. |
| 장치 셸에 직접 입력 | `Terminal`에서 **콘솔 설정(`>_`) → 콘솔 입력**을 선택합니다. 키 입력은 즉시 전송됩니다. **로그 보기**로 돌아가면 직접 입력이 꺼집니다. |
| 오류가 발생한 줄 찾기 | 상단 검색 버튼이나 `Ctrl+F`로 검색창을 열고 검색어를 입력한 뒤 `Enter`를 누르세요. `Search`에서 결과를 더블클릭하거나 `F3`와 `Shift+F3`로 다음·이전 결과로 이동합니다. 검색창에서 `Esc`를 누르면 터미널로 돌아갑니다. |
| 특정 응답 감시 | `Rules`에서 [문자·정규식·HEX 룰](docs/rules-sharing-and-regex.md)을 등록해 일치하는 로그를 강조하거나 이벤트 알림을 받습니다. |
| HEX 선택값 해석 | HEX 로그 한 줄에서 **1~8바이트**를 드래그하세요. 마우스를 놓으면 정수가 표시되고, `Shift`를 누르고 있으면 [BIN·ASCII·실수](docs/hex_selection_inspection_plan.md#사용-예와-표시-규칙)를 더 볼 수 있습니다. |
| HEX 로그 시간차 | 여러 로그를 드래그하면 바이트 수 옆에 첫 로그와 마지막 로그의 시간차(`Δt`)가 표시됩니다. 같은 시각이면 `0ms`이고 자동 줄바꿈은 한 로그로 봅니다. |
| 외부 프로그램의 통신 보기 | [COM 브리지](docs/bridge-log-verification.md)에 가상 포트 쌍의 한쪽을 지정하고 외부 프로그램에서 반대쪽을 엽니다. |
| 패킷 분석 | `Protocol`에서 [Modbus RTU](#modbus-rtu) 역할을 고르거나 **BACnet MS/TP · 패킷 분석**을 선택합니다. |
| 설정 재사용 | `Settings`의 **Profile**에서 연결 설정, 룰, 저장 명령과 시퀀스를 함께 저장하고 불러옵니다. |

### 빠른 명령에서 변수 입력하기

1. TX 옆 **+**를 누르거나 저장한 명령을 우클릭해 편집합니다. **전송할 때 변수 입력**을 켜고 명령에 `{이름}`을 넣습니다. 기존 명령은 이 옵션이 꺼져 있어 JSON이나 셸의 중괄호가 그대로 전송됩니다.
2. 자주 쓰는 형식에 맞춰 **Terminal** 또는 **HEX**를 선택합니다. **Global**은 전송할 때 해당 탭의 모드를 따릅니다.
3. 저장한 명령 버튼(`…`)이나 단축키를 누르면 입력 창이 열립니다. 포트·모드·줄 끝·미리보기와 바이트 수를 확인하고 **전송**을 누릅니다. 취소하면 보내지 않습니다.

| 모드 | 저장할 명령 | 입력할 값 | 미리보기 |
| --- | --- | --- | --- |
| Terminal | `set fan {RPM}` | RPM에 `1500` | `set fan 1500` |
| HEX | `{ID} 03 {DATA}` | ID에 `01`, DATA에 `00 64` | `01 03 00 64` |

같은 이름은 한 번 입력해 여러 위치에 사용합니다. 대소문자를 구분하며 이름은 글자 또는 `_`로 시작하고 숫자도 쓸 수 있습니다. 변수 사용 중 Terminal에서 중괄호 자체는 `{{`와 `}}`로 입력합니다. HEX 변수는 앞뒤 바이트와 띄어 쓰고 값도 HEX로 입력합니다. 길이와 체크섬은 자동 계산하지 않습니다.

변수는 최대 8종류, 이름은 32자, 값은 한 줄에 256자, 치환 위치는 128개입니다. 치환 전후 명령은 각각 16,384자까지입니다. 연결이나 명령이 바뀌면 입력 중이던 전송을 취소합니다. 입력값을 템플릿이나 TX 입력 기록에 저장하지 않지만 **실제 전송 내용은 TX 로그에 남습니다.**

변수 명령을 처음 지원한 버전의 프로필도 읽을 수 있습니다. 새 버전에서 프로필을 저장하면 변수 원문은 `CommandTemplate`에 따로 기록됩니다. 구버전 앱에서는 이 항목이 보이지 않고 프로필을 다시 저장하면 사라질 수 있으니, 구버전으로 돌아갈 때는 프로필을 먼저 백업하세요.

### Search에서 긴 로그 탐색하기

검색 결과는 일치한 줄을 한 번씩 보여줍니다. 왼쪽 **일치 번호**를 누르면 전체 결과에서 원하는 항목으로 바로 이동합니다. 오른쪽 **페이지 번호**를 누르면 한 번에 최대 1,000줄씩 살펴볼 수 있습니다. 페이지를 넘겨도 검색 위치는 유지됩니다.

- `A5 ×17`은 같은 바이트가 17번 연속으로 나온 구간입니다. 오른쪽 `×72`는 그 줄 전체의 일치 수입니다. 일반 텍스트로 두 자리 HEX 값을 찾을 때만, 바이트로 구성된 줄에서 같은 값이 네 번 이상 연속되면 미리보기를 줄여 표시합니다.
- 마우스를 올려 전체 본문을 확인하거나, 더블클릭 또는 `Enter`로 원문을 엽니다. `F3`와 `Shift+F3`은 접힌 구간에서도 일치한 항목을 하나씩 이동합니다.
- **로그 변경**이 보이면 새로고침으로 새 로그를 포함합니다. 검색어와 조건이 그대로면 현재 일치 위치를 유지합니다.

### 이벤트 통계

**Rules**에서 **Event**를 켜면 **Events**에 포트와 룰별 발생 횟수, 최초·최근 로그 시각, 최소·평균·최대 간격이 표시됩니다. 가장 최근에 발생한 이벤트가 맨 위에 표시됩니다. 상단에는 현재 수집 상태, 전체 누적 횟수, 집계 시작 시각과 자동 재연결 성공 횟수가 표시됩니다.

- 같은 이름이라도 패턴, 모드, 방향, 대소문자·정규식 설정이 다르면 따로 집계합니다. 룰 이름 위에 포인터를 올리면 조건을 확인할 수 있습니다.
- 연결을 끊어도 누적값은 남습니다. 같은 포트에 다시 연결하거나 감지 대기열에서 입력이 누락되면 다음 발생은 횟수에만 더하고 그 시각부터 간격을 다시 잽니다. 연결 중 긴 무응답은 간격에 포함하며, 시각이 역전된 구간은 제외합니다. 유효한 간격이 없으면 `—`로 표시합니다.
- **화면 일시정지**와 **화면 지우기**(휴지통) 중에도 이벤트는 계속 집계됩니다. **Search**에서는 화면 기록에 남은 원문만 찾을 수 있습니다. 시퀀스나 파일 저장을 멈춰도 통계는 유지됩니다.
- **Events → 통계 초기화**로 연결 상태와 관계없이 모든 포트의 집계를 새로 시작합니다. 이벤트가 0건이어도 자동 재연결 기록이 있으면 초기화할 수 있습니다. 로그, 룰, 알림, 자동 시퀀스에는 영향이 없습니다. 앱을 종료해도 집계는 지워집니다. 최대 1,024개 포트·룰 조합을 구분하고 이후 새 조합은 전체 횟수와 한도 초과 횟수에만 포함합니다.

### 프로필 초기화와 복구

**Settings → Profile → Reset**을 확인하면 저장 전 편집을 포함한 현재 프로필을 별도 JSON으로 백업하고 현재 탭의 기본 설정을 미리 보여 줍니다. 백업에 실패하면 초기화하지 않습니다. **Save**로 확정하거나 **Load**로 이 탭의 저장본을 복원하세요. 미리보기 중에도 [공통 목록과 화면 설정](docs/serial-tabs.md)은 모든 탭에 함께 반영됩니다.

저장본이 없거나 비어 있거나 손상된 경우 **Load**를 눌러도 미리보기와 백업 경로가 유지됩니다. 파일을 복구한 뒤 다시 불러오세요. **Save** 또는 기존 저장본 복원이 성공할 때까지 이 탭의 자동 저장, 배경 프리셋 변경, Modbus 설정 저장, AI 시퀀스 저장·삭제가 보류됩니다.

초기화 직전 상태를 복구하려면 모든 창을 닫고 `%LOCALAPPDATA%\SerialMonitor\profiles`에서 기존 `default.json`을 다른 이름으로 옮긴 뒤 원하는 `default.json.before-reset-*.json`을 `default.json`으로 복사해 다시 실행하세요.

## 시퀀스와 RX Check

`Sequences`에서 **TX**는 명령을 보내고 **RX Check**는 수신 데이터에서 기대한 패턴을 찾습니다.
예를 들어 `status`에 `CRLF`를 붙여 보낸 뒤 1초 안에 `STATE=READY`가 들어오는지 확인할 수 있습니다.

1. [문자·HEX 응답 검사 예제](docs/sequence_rx_example.json)를 저장하고 **시퀀스 관리 → JSON 불러오기**로 엽니다. 이때는 명령을 보내지 않습니다.
2. 실행 전에 **모든 단계**의 명령, 줄 끝, 응답 패턴과 반복 횟수를 장치 사양에 맞춥니다. HEX 응답 패턴에서 `??`는 임의의 한 바이트입니다.
3. 시퀀스를 실행하고 **실행 결과**에서 회차별 판정과 수신 원본을 확인합니다. 패턴이 일치하지 않아도 다음 단계로 진행합니다.

편집·삭제 창을 연 뒤 AI나 CLI가 대상 시퀀스 또는 단계를 교체하거나 선택을 바꾸면 변경을 적용하지 않습니다. 대상을 다시 선택하세요.

**자동 재연결**을 켜면 예기치 않게 연결이 끊겨도 GUI 시퀀스는 재연결 후 이어서 실행됩니다.
이때 전송에 실패한 단계는 재시도하므로 장치가 같은 명령을 두 번 받을 수 있습니다. 재연결을 기다리는 중에 **Stop**을 누르면 실행이 취소됩니다.

[시퀀스 작성·대기·일시정지](docs/sequence_authoring.md) · [응답 검사 없이 반복 전송하는 예제](docs/sequence_examples.json)

## Modbus RTU

`Protocol`에서 PC의 역할을 고릅니다. 역할을 선택하거나 제품 JSON을 불러오는 것만으로는 송신하지 않습니다.

| 목적 | 선택할 역할 | 확인할 내용 |
| --- | --- | --- |
| 통신 분석 | [통신 모니터링](docs/modbus-rtu-analysis.md) | 같은 번호의 요청과 응답을 찾아 CRC, PC에서 관측한 시간 간격, 값과 비트 변화를 확인합니다. |
| 장치 읽기·쓰기 | [장치 직접 시험](docs/modbus-rtu-monitor.md) | 같은 버스의 다른 마스터를 중지하고 장치 ID와 전송 주소 범위(0부터 시작)를 확인하세요. **선택 그룹 읽기**는 한 그룹을 한 번, **자동 읽기**는 포함한 모든 그룹을 반복해서 읽습니다. |
| 마스터 시험 | [장치 시뮬레이터](docs/modbus-roles-and-sensor-simulator.md) | 같은 ID의 실제 장치를 분리하고 **응답 시작**을 누르면 PC가 장치 역할을 합니다. **응답 시험**에서 다음 요청 한 번에 지연, 응답 누락, CRC 오류 또는 예외 응답을 예약할 수 있습니다. |

레지스터에 이름과 단위를 표시하려면 **통신 모니터링 → 장치 정의**에서 [제품 JSON을 불러와 장치 ID에 연결](docs/modbus-rtu-analysis.md#장치-정의로-해석)하세요.
[PDF 설명서로 제품 JSON 만들기](docs/modbus_sensor_authoring.md)와 [같은 제품으로 읽기 그룹 만들기](docs/modbus-rtu-monitor.md#제품에서-읽기-그룹-만들기)를 참고하세요.

<a id="ai-skill-install"></a>
<a id="ai-plugin-install"></a>

## AI 플러그인과 스킬

AI가 실행되는 컴퓨터에 **`serial-monitor`** 하나를 설치하세요. Windows PowerShell과 Linux 터미널에서 같은 Git 명령을 사용합니다. WSL 또는 VS Code Remote-SSH라면 해당 Linux 터미널에서 실행하세요.

**기본은 CLI이며 Windows에는 Python이 필요 없습니다.** MCP는 필요할 때만 등록하세요.
Linux에서는 처음 SSH 공유를 시작할 때 기존 Python 3을 사용하거나 [계정 전용 Python을 자동으로 준비](docs/ssh-serial-agent.md#python-자동-준비)합니다.

**기존 v1.10.0 사용자**는 Plugin 탭에 **메모리 열기**가 보이면 [설치형 또는 포터블](https://github.com/Establers/custom-serial-monitor/releases/tag/v1.10.0)을 다시 받으세요. 갱신본에는 **프로젝트 노트 열기**와 플러그인 v1.5.0이 포함됩니다. 앱 버전은 그대로입니다. Git으로 설치한 플러그인은 별도로 업데이트하세요.

**Codex 설치**

```sh
codex plugin marketplace add https://github.com/Establers/custom-serial-monitor.git
codex plugin add serial-monitor@serial-monitor-tools
```

**Git으로 설치한 플러그인 업데이트**

```sh
codex plugin marketplace upgrade serial-monitor-tools
codex plugin list
```

Codex 데스크톱을 다시 실행하거나 CLI에서 새 세션을 시작하세요. 두 스킬이 함께 설치됩니다.

| AI 실행 위치 | 동작 방식 |
| --- | --- |
| Windows | [`serial-monitor-control`](skills/serial-monitor-control/SKILL.md)로 PowerShell에서 `serialctl.exe`를 실행합니다. 앱과 같은 계정을 사용하세요. |
| Linux·WSL·Remote-SSH | Windows 앱에서 [SSH로 시리얼 공유](docs/ssh-serial-agent.md)를 켜세요. [`serial-monitor-ssh`](skills/serial-monitor-ssh/SKILL.md)로 Linux CLI 또는 직접 연결한 공유 MCP를 사용합니다. |

플러그인 v1.5.0부터 빌드·퓨징 방법과 프로토콜·테스트 기록은 [프로젝트별 전용 노트](docs/agent_plugins.md#프로젝트별-전용-노트) 한 파일에 모읍니다.
새 노트는 기본적으로 영어로 작성합니다. 기존 노트의 언어는 유지하고 대화에는 사용자의 언어로 답합니다.
업데이트한 앱의 **Plugin → Windows 빠른 시작 → 프로젝트 노트 열기**에서 `%USERPROFILE%\.serial-monitor\skills\docs\`를 엽니다.
Linux·Remote-SSH에서는 해당 계정의 `~/.serial-monitor/skills/docs/`를 사용합니다.
조회만 하면 파일을 만들지 않습니다. 기존 노트는 자동으로 가져오거나 삭제하지 않습니다.

<details>
<summary>기존 Linux 전용 플러그인에서 전환하기 (최초 1회)</summary>

`codex plugin list`의 설치 목록에 `serial-monitor-linux`가 있을 때만 아래 명령을 Linux에서 실행하세요.

```sh
codex plugin remove serial-monitor-linux@serial-monitor-tools
codex plugin marketplace upgrade serial-monitor-tools
codex plugin add serial-monitor@serial-monitor-tools
```

</details>

기본 SSH 공유에서는 연결 상태와 저장된 캡처를 조회할 수 있습니다. 새 RX 수집과 명령 송신은 별도 허용이 필요합니다.
[터미널 제어](docs/ai_control.md#실행-중인-터미널의-cli-제어)는 기본적으로 꺼져 있습니다. 방패에서 허용한 권한은 같은 Windows 계정의 모든 터미널에 적용되며 바꿀 때까지 유지됩니다. Linux에서 접근할 탭은 **SSH 공유**로 따로 지정하세요.

> Serial Monitor의 연결 상태와 최근 저장된 RX를 확인해 줘. 장치에 데이터를 보내거나 연결을 바꾸지 마.

[Claude Code·GitHub Copilot 설치](docs/agent_plugins.md) · [Windows 단독 스킬](docs/agent_skills.md)

<a id="cli-mcp"></a>

## CLI와 MCP

COM 포트는 앱이 열고, CLI와 MCP는 해당 탭을 통해 명령을 보내거나 RX를 수집합니다.
앱을 실행한 뒤 설치 폴더나 포터블 폴더에서 PowerShell로 아래 명령을 실행하세요. 장치에 송신하지 않고 지원 기능, 탭 목록, 앱 호환성을 확인합니다.

```powershell
.\tools\serialctl.exe describe --json
.\tools\serialctl.exe instances
.\tools\serialctl.exe doctor
```

탭이 여러 개라면 `instances` 결과에서 대상 ID를 골라 `doctor --instance <instanceId>`로 확인하세요. `compatible`과 `warnings`를 먼저 살펴보세요.

읽기 전용 조회는 `serialctl.exe --read-only status`로 실행합니다. [선택 사항인 MCP](docs/agent_plugins.md#선택-사항-mcp)는 `serialctl.exe mcp --read-only`로 조회만 허용할 수 있습니다. 현재 세션의 도구 목록은 `tools/list`로 확인합니다.
[명령과 권한 비교](docs/automation-compatibility.md) · [검증 방법](docs/ai_control.md#검증-범위)

[CLI·MCP 제어와 캡처 내보내기](docs/ai_control.md) · [Modbus 읽기·쓰기와 응답 검증](docs/automation-modbus.md) · [자동화용 RX Check 형식](docs/automation-rx-check.md) · [단독 스킬 설치](docs/agent_skills.md)

## 사용 범위

- `Terminal`과 `HEX`를 전환하면 화면 기록과 검색 결과가 지워집니다. 진행 중인 파일 기록은 계속됩니다. HEX 로그는 16진수 텍스트로 저장됩니다.
- 자동 재연결은 같은 COM 포트 이름을 사용합니다. Windows가 다른 번호를 할당하면 포트를 다시 선택하세요. 중단된 브리지는 직접 시작해야 합니다.

<details>
<summary>콘솔 입력, 검색, 로그와 시퀀스 결과 문제 해결</summary>

- **입력한 글자가 두 번 보이면** 콘솔 설정에서 **로컬 에코**를 끄세요. `Ctrl+C`는 선택한 글자가 있을 때 복사하고, 선택이 없으면 장치로 보냅니다. [Enter·Backspace·수신 줄바꿈 설정](docs/known_limitations.md#direct-terminal-input)
- **로그에서 복사하거나 마커를 남기려면** 로그를 우클릭하세요. **복사**(`Ctrl+C`)와 **빠른 마커 추가**(`Ctrl+M`) 옆에 단축키가 표시됩니다. **자동 스크롤**을 켜면 항목 왼쪽에 체크 표시가 나타납니다.
- **클립보드가 잠시 사용 중이면** 로그 복사를 자동으로 재시도합니다. 새 내용을 복사하거나 탭을 전환하면 이전 복사의 재시도를 취소합니다.
- **MOCK 순번 누락**은 모의 포트에서만 검사합니다. 실제 포트의 수신 누락 여부는 장치의 순번과 통신 오류를 함께 확인하세요.
- **검색 결과에 새 로그가 없으면** `Enter` 또는 `Refresh`로 갱신하세요. `Shift+Enter`는 마지막 일치 항목부터 보여 줍니다. 파일에 저장한 전체 기록은 [저장 로그 분석](docs/log-reanalysis.md)에서 검색하세요.
- **오래된 검색 결과도** 갱신 전까지 원문을 보관합니다. 화면에서 밀려난 결과는 가능한 범위에서 더 작게 저장합니다. [로그 보관량과 메모리 사용](docs/history-retention-validation.md#화면-메모리-제한)
- **필터를 바꾸면** 기존 화면을 유지한 채 로그를 다시 구성합니다. 보관 한도에 도달하면 한 줄로 합쳐진 오래된 수신 조각이 함께 지워질 수 있습니다. 파일 로그는 유지됩니다.
- **HEX 패킷이 나뉘면** `Settings`의 **HEX timeout**에 마우스를 올려 조정 방법을 확인하세요.
- **정규식 검사가 시간 초과로 멈추면** 빈 문자열에 반복해서 일치하는 패턴을 수정하고 룰을 다시 적용하세요.
- **긴 응답은** 실행 결과에서 **이전 RX 구간**과 **다음 RX 구간**으로 나눠 봅니다. RX 파일 읽기에 실패하면 파일을 복구한 뒤 **새로고침**을 눌러 선택한 단계의 첫 구간부터 다시 읽으세요.
- **로그 파일 열기나 경로 복사에 10초 넘게 걸리면** 오류가 표시됩니다. 진행 중인 파일 확인이 끝난 뒤 다시 시도하세요.

</details>

## 개발

### 클라우드에서 Windows 빌드 및 배포

워크플로가 기본 브랜치에 반영되면 GitHub의 **Actions → Windows release → Run workflow**에서 실행합니다.
Windows에서 Debug·Release 빌드와 테스트를 통과하면 설치 파일, 포터블 ZIP, 플러그인 ZIP, 스킬 ZIP과 각각의 SHA-256 파일을 만듭니다.
패키징 스크립트나 설치 설정, 릴리스 워크플로를 변경한 PR에서는 CI와 병렬로 시험 빌드만 실행합니다.

| 목적 | `release_tag` | `publish` | 결과 |
| --- | --- | --- | --- |
| 빌드 확인 | 비움 | 끔 | 실행 화면의 **Artifacts**에서 `SerialMonitor-win-x64-*` 다운로드 |
| 공개 전 검토 | 새 태그 `vX.Y.Z` | 끔 | **Releases**에 초안 생성. 검토 후 초안에서 **Publish release** 선택 |
| 즉시 공개 | 새 태그 `vX.Y.Z` | 켬 | 최신 정식 릴리스로 공개 후 GitHub Pages의 업데이트 목록 갱신 |

시험 빌드도 패키징 전에 WinUI와 CLI의 `Version`, [설치 스크립트](installer/SerialMonitor.iss)의 `MyAppVersion`이 모두 같은지 확인합니다.
릴리스는 `main`에서 세 버전과 일치하는 태그 `vX.Y.Z`로 실행하고 `docs/release_notes_vX.Y.Z.md`를 같은 커밋에 포함하세요.
저장소 루트에서 `pwsh -NoProfile -File scripts/test_release_version.ps1`로 검사 규칙을 로컬에서 테스트할 수 있습니다. 기존 태그와 초안은 덮어쓰지 않습니다.
공개 전에 [설치 및 업그레이드 점검표](docs/installer_deployment.md#verification-checklist)를 확인하세요.
공개 후 업데이트 목록 갱신만 실패하면 **Actions → Publish update manifest**를 다시 실행하세요.

### 로컬 빌드

Windows x64에서 [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0) 11.0.101 이상을 사용하세요.
시스템에 호환되는 SDK가 없으면 [global.json](global.json)이 저장소 루트의 `.dotnet` 폴더도 확인합니다.
로컬 SDK만 사용하는 경우 개발용 EXE를 직접 실행할 PowerShell에서 `$env:DOTNET_ROOT = (Resolve-Path .\.dotnet).Path`를 설정하세요.
저장소 루트에서 빌드가 성공한 뒤 테스트를 실행합니다.

```powershell
dotnet build SerialMonitor.WinUI\SerialMonitor.WinUI.sln -c Release
dotnet test SerialMonitor.WinUI\SerialMonitor.WinUI.sln -c Release --no-build -m:1
```

### 장치 없이 확인하기

**GUI**는 Debug 빌드에서 **Test → Show MOCK test port**를 켜고 `[TEST] MOCK`에 연결하세요.

**CLI**는 위 Release 빌드 후 [연습용 온습도 센서](docs/modbus_sensor_example.json)의 예시 응답으로 시험할 수 있습니다.
다음 두 명령은 GUI나 COM 연결 없이 실행되며 장치에 데이터를 보내지 않습니다.

```powershell
$cli = '.\SerialMonitor.Cli\bin\Release\net11.0\serialctl.exe'
& $cli modbus build --unit 1 --function 3 --address 0 --quantity 2
& $cli modbus decode --request-hex 010300000002C40B --response-hex 01030400FA01F4DA15
```

첫 명령은 장치 ID 1의 주소 0과 1을 읽는 요청 `010300000002C40B`를 만듭니다.
두 번째 명령은 예시 응답의 CRC를 검사하고 `data.response.values`에 `[250, 500]`을 반환합니다.
센서 JSON의 배율 `0.1`을 적용하면 온도 25.0 °C, 습도 50.0 %입니다.

## 문서

| 주제 | 안내 |
| --- | --- |
| 통신과 화면 | [시리얼 제어선](docs/serial-control-lines.md) · [HEX 버스 사용률](docs/bus_utilization.md) · [도구 패널 배치](docs/inspector-docking.md) · [알려진 제한 사항](docs/known_limitations.md) |
| 개발과 검증 | [개발 워크플로](docs/development-workflow.md) · [아키텍처](docs/architecture.md) · [수동 테스트](docs/manual_test_checklist.md) · [STM32 장치 테스트](docs/device-test-development-guide.md) |
| 배포 | [포터블 빌드](docs/portable_deployment.md) · [설치 파일 만들기](docs/installer_deployment.md) · [릴리스 기록](https://github.com/Establers/custom-serial-monitor/releases) |

## 라이선스

[MIT License](LICENSE). 번들 JetBrains Mono 글꼴은 [SIL Open Font License](SerialMonitor.WinUI/Assets/xterm/fonts/OFL.txt)를 따릅니다.

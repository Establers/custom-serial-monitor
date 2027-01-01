# v1.10.0 변경 사항

> **v1.10.0 배포 파일 갱신 · 2027-01-01**
>
> 앱은 **v1.10.0**, 통합 플러그인과 스킬은 **v1.5.0**입니다. 이전 v1.10.0에서는 새 버전 알림이 표시되지 않습니다. 아래에서 설치형 또는 포터블과 해당 체크섬을 다시 받으세요.
>
> **프로젝트별 노트**에 빌드·퓨징 방법, 프로토콜 분석, 테스트 패킷과 실제 RX 결과를 함께 기록합니다. 여러 에이전트가 같은 호스트와 계정에서 같은 펌웨어 경로를 사용하면 한 파일을 재사용합니다. 새 노트는 기본적으로 영어로 작성하고 기존 노트의 언어와 명령어·RX 원문은 유지합니다.
>
> Windows 앱의 **Plugin → Windows 빠른 시작 → 프로젝트 노트 열기**에서 `%USERPROFILE%\.serial-monitor\skills\docs\`를 엽니다. Linux·WSL·Remote-SSH는 해당 계정의 `~/.serial-monitor/skills/docs/`를 사용합니다. 기존 공용 노트는 자동으로 옮기거나 삭제하지 않습니다. [노트 사용법](https://github.com/Establers/custom-serial-monitor/blob/main/docs/agent_plugins.md#프로젝트별-전용-노트)
>
> - [Windows 설치형](https://github.com/Establers/custom-serial-monitor/releases/download/v1.10.0/SerialMonitorSetup.exe) · [SHA-256](https://github.com/Establers/custom-serial-monitor/releases/download/v1.10.0/SerialMonitorSetup.exe.sha256)
> - [Windows 포터블](https://github.com/Establers/custom-serial-monitor/releases/download/v1.10.0/SerialMonitorPortable.zip) · [SHA-256](https://github.com/Establers/custom-serial-monitor/releases/download/v1.10.0/SerialMonitorPortable.zip.sha256)
> - [Windows·Linux 통합 플러그인](https://github.com/Establers/custom-serial-monitor/releases/download/v1.10.0/SerialMonitorPlugin.zip) · [SHA-256](https://github.com/Establers/custom-serial-monitor/releases/download/v1.10.0/SerialMonitorPlugin.zip.sha256)
> - [Windows 단독 스킬](https://github.com/Establers/custom-serial-monitor/releases/download/v1.10.0/SerialMonitorSkills.zip) · [SHA-256](https://github.com/Establers/custom-serial-monitor/releases/download/v1.10.0/SerialMonitorSkills.zip.sha256)
>
> **Windows**에서는 Python 없이 기본 CLI를 사용합니다. MCP는 선택 사항이며 기존 수동 등록과 사용자 권한은 유지됩니다. 갱신한 앱에서는 **메모리 열기** 버튼의 이름이 **프로젝트 노트 열기**로 바뀝니다.
>
> **Linux**에서는 첫 SSH 공유 시 기존 Python 3을 사용합니다. 없으면 [계정 전용 Python 3.15.3](https://github.com/Establers/custom-serial-monitor/blob/main/docs/ssh-serial-agent.md#python-자동-준비)을 다운로드해 SHA-256을 검증하고 재사용합니다. 최초 다운로드에 인터넷 연결이 필요합니다.
>
> **AI 플러그인**은 양쪽 모두 `serial-monitor@serial-monitor-tools` 하나입니다. Git으로 설치했다면 [플러그인 업데이트](https://github.com/Establers/custom-serial-monitor/blob/main/docs/agent_plugins.md#업데이트) 후 새 세션을 시작하세요. 기존 Linux 전용 플러그인은 [전환 안내](https://github.com/Establers/custom-serial-monitor/blob/main/docs/ssh-serial-agent.md#기존-linux-전용-플러그인에서-전환)를 따르세요.
>
> 기존 태그와 GitHub의 자동 생성 소스 압축본은 최초 공개 시점을 가리킵니다. 이번 배포의 [전체 소스](https://github.com/Establers/custom-serial-monitor/tree/a9786ba50c52e9b20a6e9c3a1f40a6032340da46)와 [Windows·Linux CI 결과](https://github.com/Establers/custom-serial-monitor/actions/runs/53135587191)를 확인하세요.

시리얼 로그를 보면서 같은 창에서 펌웨어를 빌드할 수 있습니다. 저장해 둔 로그는 장치를 다시 연결하지 않고 별도 탭에서 분석할 수 있습니다.

## 로컬 터미널과 플러그인

- **+ → 터미널**에서 셸과 작업 폴더를 선택하세요. 자주 쓰는 셸을 기본 터미널로 지정할 수 있습니다.
- 터미널의 **플러그인** 방패에서 CLI와 MCP의 읽기 및 입력 권한을 설정할 수 있습니다. 처음에는 꺼져 있습니다. 허용한 권한은 같은 Windows 계정의 모든 터미널에 적용되며 앱을 다시 열어도 유지됩니다.
- Linux에서 사용할 터미널은 해당 탭에서 **SSH 공유**를 따로 켜세요. SSH 연결을 끊거나 터미널을 다시 시작하면 원격 공유가 해제됩니다.

## 저장 로그 분석과 HEX 표시

- **Log → 로그 저장 및 내보내기 → 저장 로그 분석…**에서 시리얼 로그를 여세요. 분할 파일을 함께 선택하면 번호가 이어지는 구간을 연속해서 읽습니다.
- 읽기 전용 탭에서 원문과 검색 결과, Modbus RTU 및 BACnet MS/TP 패킷을 전체 범위에 걸쳐 탐색할 수 있습니다. 큰 HEX 로그를 연속으로 스크롤할 때의 지연도 줄였습니다.
- HEX 로그에서 1~8바이트를 선택하면 정숫값이 표시됩니다. `Shift`를 누르고 있으면 BIN, ASCII와 바이트 수에 맞는 실숫값도 볼 수 있습니다.

## Modbus RTU와 연결 안정성

- 읽기 그룹, 연결된 장치, 명령과 시리얼 설정을 한 파일로 공유할 수 있습니다. 시뮬레이터의 마지막 값도 선택해 포함할 수 있습니다. 가져올 때는 미리보기에서 적용할 항목을 고르세요.
- 최근 통신을 요청별로 묶어 대응하는 응답을 확인할 수 있습니다. 재시도 때 송신한 내용이 그대로 돌아온 경우 응답으로 잘못 처리하는 문제를 고쳤습니다.
- COM 로그 표시가 멈춘 뒤 화면을 복구하는 동작과 SSH 연결 재시도를 개선했습니다. 연결을 끊거나 앱을 닫을 때 드라이버와 로그 기록을 기다리는 시간도 제한했습니다.

> **저장 로그 분석 시 주의** · 외부 프로그램이 파일의 수정 시각을 유지하며 내용을 바꾸는 조건에서 [이전 CI의 무결성 검사 한 건](https://github.com/Establers/custom-serial-monitor/actions/runs/52916591992)이 실패한 적이 있습니다. 분석 중에는 원본을 수정하지 말고, 수정했다면 다시 불러오세요.

## 업데이트

로그 수집과 파일 전송을 마치고 앱을 종료하세요. Windows 10/11 x64에서 `SerialMonitorSetup.exe`를 실행하거나 `SerialMonitorPortable.zip`을 새 폴더에 모두 풀고 `SerialMonitor.WinUI.exe`를 실행하세요. 별도로 설치한 플러그인과 스킬도 함께 업데이트하세요.

설치 파일과 앱에는 게시자 서명이 없습니다. 실행 전에 다운로드한 파일의 SHA-256을 함께 제공하는 `.sha256` 파일과 대조하세요.

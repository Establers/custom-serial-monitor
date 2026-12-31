# v1.10.0 변경 사항

> **v1.10.0 배포 파일 갱신 · 2026-12-31**
>
> 설치형·포터블·플러그인·스킬을 같은 버전으로 다시 배포했습니다. 이전 v1.10.0을 사용 중이라면 아래 파일과 체크섬을 다시 받으세요. 앱과 플러그인의 버전 번호는 그대로입니다.
>
> - [Windows 설치형](https://github.com/Establers/custom-serial-monitor/releases/download/v1.10.0/SerialMonitorSetup.exe) · [SHA-256](https://github.com/Establers/custom-serial-monitor/releases/download/v1.10.0/SerialMonitorSetup.exe.sha256)
> - [Windows 포터블](https://github.com/Establers/custom-serial-monitor/releases/download/v1.10.0/SerialMonitorPortable.zip) · [SHA-256](https://github.com/Establers/custom-serial-monitor/releases/download/v1.10.0/SerialMonitorPortable.zip.sha256)
> - [Windows·Linux 통합 플러그인](https://github.com/Establers/custom-serial-monitor/releases/download/v1.10.0/SerialMonitorPlugin.zip) · [SHA-256](https://github.com/Establers/custom-serial-monitor/releases/download/v1.10.0/SerialMonitorPlugin.zip.sha256)
> - [Windows 단독 스킬](https://github.com/Establers/custom-serial-monitor/releases/download/v1.10.0/SerialMonitorSkills.zip) · [SHA-256](https://github.com/Establers/custom-serial-monitor/releases/download/v1.10.0/SerialMonitorSkills.zip.sha256)
>
> **Windows**에서는 Python 없이 기본 CLI를 사용합니다. MCP는 선택 사항이며 기존 수동 등록과 사용자 권한은 유지됩니다. 앱 폴더의 PowerShell에서 `.\tools\serialctl.exe describe --json`을 실행해 `features`에 `read-only-cli`가 있으면 갱신된 빌드입니다.
>
> **Linux**에서는 첫 SSH 공유 시 기존 Python 3을 사용합니다. 없으면 [계정 전용 Python 3.15.3](https://github.com/Establers/custom-serial-monitor/blob/main/docs/ssh-serial-agent.md#python-자동-준비)을 다운로드해 SHA-256을 검증하고 재사용합니다. 최초 다운로드에 인터넷 연결이 필요합니다.
>
> **AI 플러그인**은 양쪽 모두 `serial-monitor@serial-monitor-tools` 하나입니다. Git으로 설치했다면 [플러그인 업데이트](https://github.com/Establers/custom-serial-monitor/blob/main/docs/agent_plugins.md#업데이트) 후 새 세션을 시작하세요. 기존 Linux 전용 플러그인은 [전환 안내](https://github.com/Establers/custom-serial-monitor/blob/main/docs/ssh-serial-agent.md#기존-linux-전용-플러그인에서-전환)를 따르세요.
>
> 기존 태그와 GitHub의 자동 생성 소스 압축본은 최초 공개 시점을 가리킵니다. [갱신된 앱 코드](https://github.com/Establers/custom-serial-monitor/tree/54d96500199ddf877e490a04e3cb6086cc8daf07)를 확인하세요.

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

## 업데이트

로그 수집과 파일 전송을 마치고 앱을 종료하세요. Windows 10/11 x64에서 `SerialMonitorSetup.exe`를 실행하거나 `SerialMonitorPortable.zip`을 새 폴더에 모두 풀고 `SerialMonitor.WinUI.exe`를 실행하세요. 별도로 설치한 플러그인과 스킬도 함께 업데이트하세요.

설치 파일과 앱에는 게시자 서명이 없습니다. 실행 전에 다운로드한 파일의 SHA-256을 함께 제공하는 `.sha256` 파일과 대조하세요.

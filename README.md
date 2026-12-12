<div align="center">
  <img src="icon.PNG" width="80" alt="Serial Monitor" />
  <h1>Serial Monitor</h1>
  <p>UART 로그 수집과 반복 검증을 위한 Windows 시리얼 모니터</p>
  <p>
    <a href="https://github.com/Establers/custom-serial-monitor/releases/latest"><img src="https://img.shields.io/github/v/release/Establers/custom-serial-monitor?display_name=tag&style=flat-square" alt="Latest release" /></a>
    <a href="https://github.com/Establers/custom-serial-monitor/actions/workflows/ci.yml"><img src="https://github.com/Establers/custom-serial-monitor/actions/workflows/ci.yml/badge.svg" alt="CI" /></a>
    <img src="https://img.shields.io/badge/Windows-10%20%7C%2011-0078D4?style=flat-square" alt="Windows 10 and 11" />
    <a href="LICENSE"><img src="https://img.shields.io/badge/license-MIT-2ea44f?style=flat-square" alt="MIT License" /></a>
  </p>
  <p>
    <a href="#다운로드">다운로드</a> ·
    <a href="#ai-plugin-install">AI 플러그인</a> ·
    <a href="docs/release_notes_v1.7.4.md">v1.7.4 변경 사항</a> ·
    <a href="#문서">문서</a>
  </p>
</div>

<p align="center">
  <a href="docs/media/serial-monitor-promo-ko.mp4"><img src="docs/media/serial-monitor-promo-ko.gif" width="800" alt="시퀀스의 반복 전송과 RX Check, 룰의 이벤트·강조·필터, AI 플러그인 제어를 소개하는 20초 한국어 영상" /></a>
</p>

## 다운로드

| 배포 형식 | 파일 | 실행 방법 |
| --- | --- | --- |
| 설치형 | [SerialMonitorSetup.exe](https://github.com/Establers/custom-serial-monitor/releases/latest/download/SerialMonitorSetup.exe) | 설치 후 시작 메뉴에서 실행 |
| 포터블 | [SerialMonitorPortable.zip](https://github.com/Establers/custom-serial-monitor/releases/latest/download/SerialMonitorPortable.zip) | 전체 압축 해제 후 `SerialMonitor.WinUI.exe` 실행 |

Windows 10/11 **x64**와 Microsoft Edge WebView2 Runtime이 필요합니다.
현재 설치 파일은 코드 서명이 없어 SmartScreen에서 게시자 확인 경고가 표시될 수 있습니다.
배포 파일의 SHA-256 체크섬은 [릴리스 페이지](https://github.com/Establers/custom-serial-monitor/releases/latest)에서 확인할 수 있습니다.

## 주요 기능

| 영역 | 기능 |
| --- | --- |
| 통신 | Terminal·HEX 보기, 직접 입력, 자동 재연결, COM 브리지 |
| 시퀀스 | 명령 반복 전송, RX Check 응답 검사, 회차별 결과, JSON 공유 |
| 룰 | 문자·HEX 규칙으로 이벤트 탐지, 강조·필터·알림 |
| AI 플러그인 | Codex·Claude Code·GitHub Copilot에서 명령 전송과 RX 수집 |
| 로그 | 파일 기록·회전·내보내기, 검색·필터, 시간별 이동 |
| 프로토콜 | Modbus RTU·BACnet MS/TP 분석, Modbus RTU 자동 폴링·레지스터 표·직접 쓰기·설정 저장 |
| 프로필 | 연결 설정·룰·명령·시퀀스 저장 및 불러오기 |

수신 과부하와 백그라운드 오류는 하단 **Health** 상태에서 확인할 수 있습니다.

## 시작하기

1. **연결** — `Port`와 `Baud`를 선택하고 `Connect`를 누릅니다. 인코딩과 줄 끝은 `Settings`에서 설정합니다.
2. **수신 확인** — `Terminal` 또는 `HEX` 모드에서 장치의 RX/TX를 확인합니다.
3. **기록** — `Log` 탭에서 저장 폴더를 지정하고 `LOG ON`으로 파일 기록을 시작합니다.
4. **검증** — 룰로 이벤트를 탐지하거나, 저장 명령과 시퀀스로 시험 절차를 반복합니다. 설정은 프로필로 저장합니다.

파일 기록을 켜기 전의 데이터도 화면에 보관 중이면 `로그 내보내기...`로 저장할 수 있습니다.

`Settings`에서 **HEX timeout**에 마우스를 올리면 패킷이 나뉠 때의 조정 방법을 볼 수 있습니다.
`Protocol`에서는 역할 선택기에 마우스를 올리면 송수신 방식을 확인할 수 있습니다.
직접 시험과 시뮬레이터를 선택하면 장치 충돌 방지 안내가 패널 아래에 표시됩니다.

장치 셸에 직접 입력하려면 연결 후 `Terminal` 모드에서 **콘솔 설정 아이콘(>_) → 콘솔 입력**을 선택하세요.
같은 메뉴에서 **로그 보기**를 선택하면 일반 로그 화면으로 돌아옵니다.
키 입력은 즉시 장치로 전송되며, 지원하는 편집 기능은 장치 셸에 따라 다릅니다.
선택한 텍스트가 있을 때 Ctrl+C는 복사하고, 선택이 없으면 장치로 전달합니다.
글자가 두 번 표시되면 같은 메뉴에서 **로컬 에코**를 끄세요. 자세한 동작은 [직접 입력 안내](docs/known_limitations.md#direct-terminal-input)를 참고하세요.

같은 메뉴에서 **Enter**, **Backspace**, **수신 줄바꿈**을 설정할 수 있습니다.
기본값은 각각 `CR`, `DEL`, `원본 유지`이며 현재 값이 메뉴에 표시됩니다.
수신 줄바꿈 보정은 콘솔 화면에만 적용되고 수신 원본·파일 로그에는 영향을 주지 않습니다.
키 설정은 해당 키를 누를 때 적용되며 붙여넣기 내용은 기존 방식으로 전송합니다. 네 설정은 프로필에 저장됩니다.

업데이트는 `About`의 `Check for updates`에서 확인합니다.

<a id="ai-skill-install"></a>
<a id="ai-plugin-install"></a>

## AI 플러그인

같은 Windows PC에서 실행 중인 Serial Monitor를 Codex·Claude Code·GitHub Copilot으로 제어할 수 있습니다.
앱이 연결한 COM 포트를 통해 명령을 보내고 실제 RX를 수집합니다.

앱의 **Plugin** 탭에서 클라이언트별 설치 명령과 연결 테스트를 확인하세요.
프로그램과 플러그인은 각각 업데이트하며, 플러그인 사용에는 프로그램 v1.6.0 이상이 필요합니다.

- [플러그인 설치·업데이트](docs/agent_plugins.md)
- [CLI/MCP 제어 가이드](docs/ai_control.md)
- [기존 단독 스킬 설치](docs/agent_skills.md)

## 사용 범위

- 검색·필터·로그 내보내기는 현재 메모리에 보관된 로그를 대상으로 합니다. 디스크 전체 로그 검색은 외부 도구를 사용합니다.
- 시간·RX/TX 표시나 필터를 바꾸면 기존 화면을 유지하며 백그라운드에서 로그를 다시 구성합니다. 그동안 수신한 로그도 보관 한도 내에서 함께 반영합니다.
- 보관 한도에 도달하면 필터가 한 줄로 합친 가장 오래된 수신 조각은 함께 지워질 수 있습니다. 파일 로그에는 영향을 주지 않습니다.
- 빈 일치를 반복하는 정규식 규칙은 검사 시간 한도를 넘으면 중지됩니다. 해당 규칙을 수정하거나 다시 적용하면 검사를 재개합니다.
- 시퀀스 결과에서 줄바꿈이 많은 Terminal 응답은 작은 구간으로 나뉩니다. **이전 RX 구간**과 **다음 RX 구간**으로 이동하세요. 저장된 수신 데이터는 그대로 유지됩니다.
- RX 기록이 끊겼다면 마지막으로 읽은 구간과 오류가 표시됩니다. 파일을 복구한 뒤 **새로고침**을 누르면 선택한 단계의 첫 구간부터 다시 읽습니다.
- 로그 파일 열기와 경로 복사는 실행할 때 파일을 확인합니다. 파일 확인이 10초를 넘으면 오류가 표시되며, 기존 확인이 끝난 뒤 다시 시도할 수 있습니다.
- 검색 버튼·Enter는 결과를 갱신하고 첫 일치 항목으로 이동합니다. Shift+Enter는 마지막 항목부터, F3·Shift+F3는 검색된 결과의 다음·이전 항목으로 이동합니다. Search 탭의 Refresh는 같은 조건일 때 보던 로그를 유지하며, 조건이 바뀌면 첫 결과부터 표시합니다. 결과는 수동으로 갱신합니다.
- [CLI·MCP](docs/ai_control.md)에서 [Modbus RTU 읽기·쓰기](docs/automation-modbus.md), [RX Check 시퀀스](docs/automation-rx-check.md), 캡처 조회와 결과 내보내기를 지원합니다. `serialctl doctor`로 실행 중인 GUI와 CLI의 호환성을 확인하세요.
- 자동 재연결은 같은 COM 포트 이름을 대상으로 하며, 중단된 시퀀스와 브리지는 자동으로 재시작하지 않습니다.
- HEX 파일 로그는 16진수 텍스트로 저장합니다. 원시 `.bin` 기록은 지원하지 않습니다.

자세한 동작과 검증 범위는 [알려진 제한 사항](docs/known_limitations.md)을 참고하세요.

## 개발

Windows x64, .NET 8 SDK, Visual Studio 2022 또는 동등한 MSBuild 환경이 필요합니다.
저장소 루트에서 실행합니다.

```powershell
dotnet build SerialMonitor.WinUI\SerialMonitor.WinUI.sln -c Release
dotnet test SerialMonitor.WinUI\SerialMonitor.WinUI.sln -c Release --no-build -m:1
```

장치 없이 검증하려면 Debug 빌드에서 `Test` 탭의 `Show MOCK test port`를 켜고 `[TEST] MOCK`에 연결합니다.
배포 패키지 생성은 [포터블 배포](docs/portable_deployment.md)와 [설치 파일 배포](docs/installer_deployment.md)를 참고하세요.

## 문서

| 문서 | 내용 |
| --- | --- |
| [시퀀스 작성](docs/sequence_authoring.md) | JSON 규격, AI 요청문, [기본 예제](docs/sequence_examples.json)와 [RX Check 예제](docs/sequence_rx_example.json) |
| [로깅 동작](docs/logging.md) | 파일 기록, 회전, 내보내기와 오류 처리 |
| [도구 패널 이동](docs/inspector-docking.md) | 패널 전체 드래그, 좌우·하단 배치와 크기 조절 |
| [연결 실패 진단](docs/connection-failure-diagnostics.md) | 원본 오류·Windows 오류 코드·확인된 포트 점유 프로그램/PID |
| [시리얼 제어선](docs/serial-control-lines.md) | CTS·DSR·DCD·RI 상태, 연결 중 DTR/RTS 조작과 RTS 송신 자동 제어 |
| [아키텍처](docs/architecture.md) | 수신 파이프라인과 백그라운드 처리 구조 |
| [Modbus RTU 분석](docs/modbus-rtu-analysis.md) | 수신값 해석, 설명서 예시 비교와 비트 변경 이력 |
| [PDF로 Modbus 제품 만들기](docs/modbus_sensor_authoring.md) | 에이전트에 전달할 지침, [JSON 파일 불러오기와 ID 연결](docs/modbus-rtu-analysis.md#장치-정의로-해석), 비트 필드와 읽기 예시 |
| [Modbus RTU 레지스터 모니터](docs/modbus-rtu-monitor.md) | 제품에서 읽기 그룹 만들기, 자동 폴링·직접 쓰기·프로필 저장과 송신 소유권 |
| [테스트 체크리스트](docs/manual_test_checklist.md) | 기능별 수동 회귀 검사 |
| [장치 테스트](docs/device-test-development-guide.md) | STM32 테스트 펌웨어와 실제 RX 기반 검증 |
| [릴리스 기록](https://github.com/Establers/custom-serial-monitor/releases) | 버전별 변경 사항과 배포 파일 |

## 라이선스

[MIT License](LICENSE). 번들 JetBrains Mono 글꼴은 [SIL Open Font License](SerialMonitor.WinUI/Assets/xterm/fonts/OFL.txt)를 따릅니다.

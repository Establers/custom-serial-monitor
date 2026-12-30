# v1.9.3 변경 사항

> **Codex 사용자 안내**
>
> 처음 배포한 플러그인과 스킬은 Codex에서 안내 본문 뒷부분이 잘릴 수 있습니다. 설치형과 포터블에 포함된 플러그인도 해당합니다. Codex에서는 아래 수정본을 사용하세요. 앱을 다시 설치할 필요는 없습니다.
>
> - Windows 및 Linux 플러그인 [SerialMonitorPlugin-Codex.zip](https://github.com/Establers/custom-serial-monitor/releases/download/v1.9.3/SerialMonitorPlugin-Codex.zip) · [SHA-256](https://github.com/Establers/custom-serial-monitor/releases/download/v1.9.3/SerialMonitorPlugin-Codex.zip.sha256)
> - Windows 단독 스킬 [SerialMonitorSkills-Codex.zip](https://github.com/Establers/custom-serial-monitor/releases/download/v1.9.3/SerialMonitorSkills-Codex.zip) · [SHA-256](https://github.com/Establers/custom-serial-monitor/releases/download/v1.9.3/SerialMonitorSkills-Codex.zip.sha256)

시리얼 통신 엔진을 Windows 네이티브 API로 교체했습니다. HEX 로그에서 값을 바로 확인하고, 자주 쓰는 명령은 바뀌는 값만 입력해 보낼 수 있습니다.

## 시리얼 통신과 브리지

- 시리얼 포트와 브리지에 Win32 송수신 엔진을 적용했습니다. 수신 버퍼를 재사용하고 송신 대기량을 제한해 장시간 통신할 때의 메모리 부담을 줄였습니다.
- 브리지에서 송신 대기 중 취소한 명령이 뒤늦게 전송되는 문제를 고쳤습니다. 일부만 전송됐거나 전송량을 확인할 수 없으면 추가 송신을 보류합니다. 장치 상태를 확인한 뒤 다시 연결하세요.
- Modbus 쓰기 확인 시 이전에 쌓인 응답을 새 응답으로 잘못 인정하는 문제를 고쳤습니다. 송신 완료 직후 도착하는 정상 응답도 처리합니다.
- 네이티브 유휴 감지 모드에서 수신 데이터 처리가 늦어져도 다음 읽기가 진행됩니다. 드라이버에서 개별 도착 시점을 확인하기 어려우면 진단 정보에 HEX 그룹이 나뉘거나 합쳐졌을 가능성을 표시합니다.

## HEX 로그와 빠른 명령

- HEX 로그 한 항목에서 1~8바이트를 드래그하면 두 바이트 순서의 정숫값을 비교할 수 있습니다. 4바이트와 8바이트는 각각 Float32와 Float64도 표시합니다.
- 빠른 명령에 `set fan {RPM}` 같은 변수를 넣을 수 있습니다. Windows 앱에서 값을 입력하고 실제 송신 내용을 미리 확인한 뒤 전송하세요.
- 큰 로그에서 검색 결과 번호나 페이지로 바로 이동할 수 있습니다. 탭을 전환하거나 로그가 계속 들어올 때 불필요한 화면 갱신도 줄였습니다.

## SSH, SFTP와 자동화

- SFTP 폴더 업로드를 병렬로 처리하고 전체 진행률을 표시합니다. 원격 텍스트 편집 시 한글 인코딩과 줄바꿈을 보존하고, 장치에서 파일이 바뀌면 저장 전에 알려 줍니다.
- SSH 빠른 명령을 검색하거나 즐겨찾기에 추가하고 터미널 옆에 고정할 수 있습니다.
- CLI와 MCP에서 포트를 예약하고, Terminal과 HEX의 로그 규칙을 일괄 관리할 수 있습니다. 기존 플러그인과 스킬은 앱과 별도로 업데이트하세요.

## 업데이트

로그 수집과 파일 전송을 마치고 앱을 종료하세요. Windows 10/11 x64에서 `SerialMonitorSetup.exe`를 실행하거나, `SerialMonitorPortable.zip`을 새 폴더에 모두 풀고 `SerialMonitor.WinUI.exe`를 실행하세요.

설치 파일과 앱에는 게시자 서명이 없습니다. 실행 전에 다운로드한 파일의 SHA-256을 함께 제공하는 `.sha256` 파일과 대조하세요.

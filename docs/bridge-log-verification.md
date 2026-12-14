# 브리지 입력 표시 확인

## 전송 통계

Bridge 탭에서 장치 포트와 가상 포트를 확인한다. 현재 전송량은 약 1초마다 실제 경과 시간과
양방향 쓰기 완료 바이트 수로 계산한다. KB는 1,024바이트다. 최장 대기 시간은 각 큐에
남은 가장 오래된 데이터의 나이다. 최대 큐는 이번 연결 또는 마지막 초기화 이후의 최대
대기 바이트와 설정 한도를 보여 준다. 연결을 끊으면 유지 시간은 마지막 값에서 멈춘다.

누적 전송·손실과 오류는 앱 시작 또는 마지막 통계 초기화 이후의 값이다. 최근 오류는
최신 5건을 표시한다. **통계 초기화**는 대기 데이터, 연결 시간, 로그 진단과 상태 표시줄의
누적 진단을 유지한다. 로그 처리나 UI 표시 누락은 두 포트 사이의 전송 손실과 별개다.

## 포트와 화면 표시

가상 포트 쌍이 COM8 ↔ COM9이면 브리지 설정에서 COM8을 선택하고,
외부 프로그램에서는 COM9를 연다. 상단 연결 포트는 별도의 장치 포트다.
장치 포트를 연결한 다음 `Start bridge`를 눌러 `BRIDGE ON`을 확인한다.

```text
외부 프로그램(COM9) → 가상 쌍(COM8) → Serial Monitor → 장치 포트
외부 프로그램(COM9) ← 가상 쌍(COM8) ← Serial Monitor ← 장치 응답
```

외부 프로그램이 보낸 데이터도 모니터 로그에 `RX`로 들어온다. 장치가
에코를 보내지 않아도 표시된다. Terminal은 선택한 인코딩으로 해석한
문자열, HEX는 바이트 값을 표시한다. 방향 표시 설정이 꺼져 있으면
`RX <` 접두사는 보이지 않는다. 외부 입력과 장치 응답은 모두 RX이며
현재 화면에서 출처별 접두사로 구분하지 않는다.

예를 들어 COM9에서 `HELLO`를 보내면 Terminal에는 `HELLO`, HEX에는
`48 45 4C 4C 4F`가 표시된다. CR/LF 없이 보내도 표시된다.
화면에 없으면 View 일시정지와 필터, 브리지 상태·전달 바이트·오류도
함께 확인한다. 포워딩 오류가 나면 브리지가 멈출 수 있다.

## 2026-11-16 확인 및 수정

현재 PC에는 COM8/COM9가 없어 설치된 COM4 ↔ COM5와 CNCA0 ↔ CNCB0를
사용한다. CNCA0를 장치 연결, CNCB0를 장치 대역, COM4를 브리지,
COM5를 외부 프로그램 대역으로 사용하는 구조다. 실물 장치에는 보내지 않는다.

수정 전 실제 WinUI 앱에서 단발 입력과 장치 응답은 Terminal/HEX 모두
표시됐고 양방향 바이트도 일치했다. 별도 회귀 검사에서는 Terminal 로그에
최대 대기 시간이 없어, 계속 입력되는 동안 idle 또는 64 KiB를 기다리는
문제를 재현했다. 원래 제보의 정확한 조건은 확인되지 않았다.

Terminal에도 HEX와 같은 50 ms 로그 묶음 마감 시간을 적용한다.
타이머는 새 묶음의 첫 바이트에서 시작하며 UTF-8/CP949 디코더는
묶음 사이에 유지한다. 실제 화면 표시에는 UI 처리 시간이 추가된다.
전송 바이트, 브리지 포워딩 타이밍과 bounded 큐 정책은 변경하지 않는다.

## 재현 가능한 검증

두 가상 쌍을 사용하는 다른 프로그램을 닫은 뒤 실행한다.

```powershell
dotnet build SerialMonitor.WinUI/SerialMonitor.WinUI.sln -c Release
$env:SERIAL_COM0COM_TEST = '1'
$env:SERIAL_COM0COM_ROUTING_TEST = '1'
dotnet test SerialMonitor.WinUI/SerialMonitor.WinUI.sln -c Release --no-build -m:1
./scripts/test_bridge_native.ps1 -AppPath ./SerialMonitor.WinUI/bin/x64/Release/net11.0-windows10.0.19041.0/win10-x64/SerialMonitor.WinUI.exe
```

다른 가상 쌍은 `-DevicePort`, `-DevicePeerPort`, `-BridgePort`,
`-ExternalPort`로 지정한다. 스크립트는 설치된 com0com 포트만 허용한다.
실제 WinUI 브리지·WebView2 화면을 검사하고 결과 JSON, 화면 텍스트와
PNG를 `artifacts/bridge-native/`에 남긴다. 공유 프로필은 저장하지 않는다.

검사 범위는 양방향 원본 바이트, 에코 없는 외부 입력의 RX 표시,
줄바꿈 없는 입력, 바이너리, 한글 분할 입력, 송신 중 연속 로그 표시,
Terminal/HEX 전환과 브리지 정지·재시작이다. 장시간 실물 UART 시험과
원래 제보에 사용한 외부 프로그램은 포함하지 않는다.

이번 실행 결과:

- Release 솔루션 빌드: 경고 0, 오류 0.
- 전체 자동 검사: Core 781개, WinUI 2,546개 통과. 별도 활성화가 필요한
  장치/드라이버 검사 19개 제외. 위 두 COM 브리지 통합 검사 스위치는 활성화했다.
- 마지막 바이트 보존 단언 보강 후 브리지 관련 119개 재검사 통과.
- 실제 WinUI 화면 검사 38개 통과. 양방향 바이트와 카운터가 일치했고,
  브리지 전송 누락·오류는 0이었다. 공유 프로필 해시도 유지됐다.

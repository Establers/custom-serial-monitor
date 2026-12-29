# NUCLEO-F103RB로 Win32 시리얼 엔진 장시간 검사

실제 앱의 `SerialService`로 ST-LINK VCP를 열고 SERIAL-LAB/1의 응답을 대조한다.
기본 시험은 즉시 수신 경로를 사용한다. `idle`을 지정하면 40ms 네이티브 유휴 시간 감지와
앱의 `LogPipeline`까지 확인한다. GUI 렌더링, 앱 파일 로거, 물리적인 USB 분리 시험은 별도다.

## 실행 준비

1. [개발 작업 흐름](../../../../docs/development-workflow.md)에 따라 빌드 위치를 확인한다.
   설정이 있으면 저장소 루트에서 `.\scripts\enter_build_workspace.ps1`을 실행한다.
2. 보드가 [SERIAL-LAB/1](../../README.md)의 115200 8N1, 흐름 제어 없음, MONITOR OFF 상태인지 확인한다.
   기존 오류·주입 카운터가 0인 보드를 사용한다. 해당 포트는 다른 프로그램에서 열지 않는다.
3. 아래 예시의 COM3를 실제 포트명으로 바꾼다. 도구는 ST-LINK USB ID `0483:374B`와 포트명을 확인한 뒤
   `ID?`, `BUILD?`, `SELFTEST`, `MONITOR?`, `STATUS?`를 순서대로 확인한다.
   포트 번호는 바뀔 수 있다. 보드 모델, 펌웨어와 실험 대상은 실행 전에 확인해야 한다.

빌드 복사본의 루트에서 PowerShell 7로 실행한다.

```powershell
$project = 'firmware/nucleo-f103rb-serial-lab/tests/Win32Soak'
dotnet build "$project/Win32Soak.csproj" -c Release
dotnet run --project $project -c Release --no-build -- offline
python -B "$project/test_audit.py"
```

다른 세션에서 이미 빌드한 특정 후보를 검사하려면 빌드할 때
`-p:SerialMonitorAppDirectory="후보 DLL 폴더의 절대 경로"`를 추가한다.
해당 폴더의 `SerialMonitor.WinUI.dll`과 `SerialMonitor.Core.dll`을 참조한다.
`offline`은 장치에 접근하지 않고 정상·누락·중복·CRC·내용·카운터 판정을 검사한다.

## 실기

결과는 실행별로 새 폴더를 지정한다. 실행 시간은 초 단위로 1~259200을 받는다.
첫 번째 명령으로 짧은 검사를 마치고 결과를 확인한 뒤 두 번째 명령으로 24시간 시험을 시작한다.

```powershell
dotnet run --project $project -c Release --no-build -- live COM3 35 ./f103rb-idle idle
dotnet run --project $project -c Release --no-build -- live COM3 86400 ./f103rb-24h
```

- 한 묶음마다 `HEX n`으로 1~4096개의 43바이트 프레임을 받고, 순번·길이·내용·CRC-16/CCITT-FALSE를 전부 검사한다.
  이어서 0x00~0xFF가 담긴 1024바이트 바이너리 ECHO를 왕복하고 `STATUS?`의 기록·명령 수와 오류를 확인한다.
  텍스트는 ASCII와 CRLF를 사용하고 바이너리에는 줄 끝을 추가하지 않는다.
- `idle`에서는 각 응답이 하나의 HEX 그룹으로 끝나야 한다. 여러 로그 조각으로 분할되더라도 이어 붙인
  원본이 일치해야 한다. 실제 선로에 긴 간격이 생기면 그룹 검사가 실패할 수 있다.
- `rollback`은 XON/XOFF 문자를 `00/00`으로 반환하는 ST-LINK에서만 쓰는 별도 시험이다.
  `idle` 대신 지정한다. 실시간 XON/XOFF 설정 거부 뒤 같은 연결에서 설정 재적용 없이
  바이너리 왕복까지 성공해야 한다. XON/XOFF를 지원하는 드라이버에서는 이 시험을 생략한다.
- `rates`를 지정하면 **실제 장치와 PC의 통신 속도를 바꾼다.** 40ms 모드에서
  9600, 19200, 38400, 57600, 230400, 460800, 921600, 115200bps 순으로
  변경 승인, 새 속도에서의 READY 수신, PING 왕복, 20프레임과 HEX 그룹을 확인한다.
  마지막 115200bps 복귀를 확인한 뒤 지정한 시간만큼 연속 시험한다.
  실패 시 자동 복구하지 않는다. 마지막 승인과 READY 기록을 확인한 후 보드 속도를 확인한다.
- 정상 완료 시 `RTU` 응답을 확인한 뒤 연결을 닫는다. 기록·리셋·자동 재전송은 수행하지 않는다.
  실패하거나 Ctrl+C로 취소하면 마지막 요청과 보드 상태를 먼저 확인한다. LAB 모드가 남을 수 있다.
  결과 폴더에 빈 파일 `stop`을 만들면 현재 묶음을 마친 후 RTU로 복귀하고 조기 종료한다.
  절전 등으로 한 묶음을 확인하는 데 45초를 넘기면 실패로 기록한다.

## 판정과 원본 재검사

- `progress.jsonl`은 시작, 식별, 각 묶음 완료, 종료 상태를 기록한다. 마지막 상태 `passed`와 종료 코드 0이 통과 조건이다.
  `running`은 진행 중이며 `stopped`는 조기 종료다. `failed`이면 `error`와 마지막 요청을 확인한다.
  `engine`은 앱 어셈블리의 모듈 ID다. CPU 누적 시간, 전용 메모리, 관리 힙과 핸들 수는 검사 프로세스 전체 값이다.
- `MaxDeliveryGapMs`는 각 송신 시작부터 첫 수신까지와 그 뒤 수신 조각 사이 간격의 최댓값이다.
  `MaxHexGapMs`는 `HEX n` 요청에만 적용한다. 이 값에는 UART 전송 시간과 스케줄링도 포함된다.
  `SerialRxOverErrorCount`는 버퍼 사용량 경고로 따로 기록한다. 오버런·프레이밍·패리티·연결 오류는 실패로 처리한다.
- `HexTiming`은 해당 시점에 마지막으로 완료한 `HEX n` 요청의 관측값이다. `First`는 송신 시작부터 첫 읽기까지,
  `LargestReadGap`과 `LargestConsumerGap`은 두 번째 조각부터 가장 긴 읽기 간격과 소비 간격을 나타낸다.
  `LargestLag`는 읽은 뒤 검사기가 데이터를 꺼내기까지 가장 오래 걸린 조각이다. `Offset`은 `rx.bin`의 바이트 위치다.
  각 표본에서 `ConsumerMs = ReadMs + LagMs - PreviousLagMs`다. 읽기 시각은 수신 스레드가 Windows의
  읽기 결과를 확인한 시점이므로 USB 및 스케줄링 영향을 받는다. 실제 선로의 바이트 간격은 별도 계측이 필요하다.
- `wire.jsonl`은 송신 시도 전 요청 번호, 내용과 수신 파일 오프셋을 남긴다. 요청 기록만으로 전송 성공을 판정할 수 없다.
  `rx.bin`은 수신 원본이며 24시간에 약 1GB를 사용한다.
- Python 3.11 이상의 표준 라이브러리만 사용하는 [독립 검증기](audit.py)는 포트를 열지 않고 저장된 요청·응답,
  전체 프레임과 매 묶음의 카운터를 다시 대조한다. `--prefix`는 진행 중 마지막으로 검증을 마친 묶음까지만 읽는다.
  시험 시작 때 출력된 `runId`를 보관해 `--run-id`로 지정한다. 모드가 기록되지 않은 초기 버전의 결과는
  `--mode immediate|idle|rollback|rates` 중 해당 값을 반드시 지정한다.
- 시작부터 종료까지 동일한 실행·엔진과 연결 세대를 확인한다. 완료된 마지막 묶음까지 목표 시간을 채워야 한다.
  기록 간 45초 초과 공백, 시간 역행, 묶음 누락은 실패다. MCU의 32비트 밀리초 카운터가 순환해도
  PC 시각과 비교할 수 있다. 시각 차이는 묶음별 2초, 전체는 2초와 누적 시간의 1%를 합한 값까지 허용한다.
  이 값은 중단 여부를 판별하는 시험 기준이다.

```powershell
$runId = Read-Host '시작할 때 보관한 runId'
Get-Content -LiteralPath ./f103rb-24h/progress.jsonl -Tail 1
python "$project/audit.py" ./f103rb-24h --seconds 86400 --mode immediate --run-id $runId --prefix
python "$project/audit.py" ./f103rb-24h --seconds 86400 --mode immediate --run-id $runId
```

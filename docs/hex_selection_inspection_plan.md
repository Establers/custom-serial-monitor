# HEX 선택값 해석

HEX 로그 한 줄에서 확인할 바이트를 드래그하고 마우스를 놓는다. 자동 줄바꿈은 한 줄로 취급한다.
HEX 탭에서 보낸 TXT 명령, SYS, MARK, 잘린 미리보기, 아직 완성되지 않아 화면 이력에 반영되지 않은 부분은 해석하지 않는다.

**목표**　장비나 명령마다 필드 위치가 달라도 로그에서 관심 있는 바이트만 드래그해 부호, 바이트 순서, 실수 값을 바로 비교한다.

**구조**　마우스를 놓으면 WebView가 짧은 선택 한 건을 확인한다. WinUI가 현재 탭의 로그에서 실제 HEX 데이터인지 확인한 뒤 WebView가 선택값을 표시한다. 드래그와 대량 선택에는 새 요청을 보내지 않는다.

**기술**　WinUI 3, C#, WebView2, 번들 xterm, JavaScript의 BigInt와 DataView를 사용한다.

**동작 명세**　아래 [사용 예와 표시 규칙](#사용-예와-표시-규칙)을 따른다. 대량 선택은 [기존 분할 처리](hex-selection-validation.md)를 유지한다.

## 공통 제약

- 별도 설정, 프로토콜 파일, 고정 필드 위치가 필요 없다. 선택 범위 밖의 명령 경계, 단위, 배율은 추정하지 않는다.
- 수신 콜백, 파일 기록, 이벤트 감지, 장치 송신을 건드리지 않는다. 원래 로그와 복사·검색 문자열에 해석을 섞지 않는다.
- [개발 절차](development-workflow.md)에 따라 `git config --local --get serialmonitor.buildRoot`를 확인한다. 경로가 설정돼 있으면 [빌드 준비 스크립트](../scripts/enter_build_workspace.ps1)로 만든 최신 복사본에서 아래 검사를 실행한다. 브라우저 검사에는 Playwright와 Edge가 필요하다.

## 우선 확인할 상황

1. HEX 탭에서 TXT로 보낸 `41 42`와 HEX로 보낸 `41 42`를 구분한다.
2. 같은 로그의 자동 줄바꿈은 이어 읽고 서로 다른 두 로그는 합치지 않는다.
3. `F 00`처럼 한 자리가 빠지면 남은 `00`만 해석해 보여주지 않는다.
4. 새 선택이나 탭 전환 뒤에 이전 요청의 응답이 도착해도 값이 바뀌지 않는다.
5. 64비트 정수의 마지막 자리와 실수의 음수 0을 보존한다.

## 사용 예와 표시 규칙

`RX < AA 55 03 FF 00 7E`에서 `FF 00`만 선택하면 드래그 중에는 `2 B`가 보인다.
여러 로그에 걸쳐 드래그하면 `24 B │ Δt 60ms`처럼 길이 옆에 첫 로그와 마지막 로그의 시각 차이가 보인다.
마우스를 놓은 뒤에도 같은 형식을 유지한다. Δt는 PC가 기록한 로그 시각을 기준으로 계산한다.
타임스탬프를 숨겨도 계산하며 두 로그의 시각이 같으면 `Δt 0ms`다. 한쪽 시각을 알 수 없으면 길이만 표시한다.
자동 줄바꿈은 한 로그로 본다. 선택 끝이 다음 줄 첫 칸에 닿아 그 줄의 문자가 하나도 포함되지 않으면 앞줄까지 계산한다.

한 로그에서 `FF 00`을 선택하면 바이트 순서별 정수를 확인할 수 있다.
마우스를 놓으면 아래처럼 읽을 수 있다. 반대 방향으로 선택해도 바이트 순서는 화면 순서다.

```text
    │ LE   255
2 B │ BE 65280 (-256)
```

LE는 첫 바이트가 하위 바이트이고 BE는 첫 바이트가 상위 바이트다. 기본 숫자는 부호 없는 정수다.
부호 있는 정수가 다를 때만 괄호에 함께 표시한다. 위 예에서 BE의 `0xFF00`은 부호 없이 읽으면 65280이고
16비트 2의 보수로 읽으면 -256이다. 양쪽 값이 같으면 `LE/BE 0`처럼 한 줄로 합친다.

| 선택 범위 | 기본 표시 | `Shift`를 누르는 동안 추가 표시 |
| --- | --- | --- |
| 1바이트 | 정수, 8자리 BIN, 출력 가능한 ASCII 문자 | 없음 |
| 2바이트 | LE·BE 정수 | 바이트별 BIN, ASCII |
| 4·8바이트 | LE·BE 정수 | 바이트 순서별 F32 또는 F64, ASCII |
| 3·5·6·7바이트 | LE·BE 정수 | ASCII |
| 그 외 | 길이와 시간차만 표시 | 없음 |

- 출력 가능한 문자가 없으면 ASCII를 생략한다. `21`~`7E`는 문자로, `20`은 `␠`로, 섞인 비출력 문자는 `·`로 표시한다. 실수는 `-0`, `NaN`, `Infinity`, `-Infinity`를 구분한다.
- 한 로그 본문 안의 연속된 완전한 바이트만 허용한다. 양끝 구분 공백은 한 칸씩 무시한다. 시간, 방향 표시, 생략 기호가 섞이거나 열 선택이면 해석을 생략한다.
- 가까운 오른쪽 여백에 표시할 수 있으면 로그를 가리지 않게 배치한다. 좁은 창에서는 줄을 나눈다. 상세 값이 들어가지 않으면 기본 표시로 돌아가며, 정수도 다 표시할 수 없으면 길이만 남긴다.
- `Shift`를 놓으면 기본 표시로 돌아간다. 전환할 때는 이미 확인한 현재 선택값만 사용한다. 로그를 다시 읽거나 장치로 전송하지 않는다.

## 데이터 확인과 표시

1. [선택 처리](../SerialMonitor.WinUI/Assets/xterm/index.html)에서 버튼을 놓은 시점의 선택과 [행 ID](../SerialMonitor.WinUI/Assets/xterm/log-navigation-terminal.js)를 확인한다. 기존 길이 계산용 문자열을 재사용하고 최대 23자만 현재 탭으로 보낸다. 큰 범위는 [기존 비동기 처리](../SerialMonitor.WinUI/Assets/xterm/hex-selection.js)만 수행한다.
2. [WinUI](../SerialMonitor.WinUI/MainWindow.HexSelection.cs)는 발신 프레임과 활성 탭, 문서, 표시 모드를 검사한다. 같은 WebView도 다른 관리 객체로 전달될 수 있어 프레임 ID를 비교한다.
3. [화면 이력](../SerialMonitor.WinUI/ViewModels/LogViewModel.VisibleHistory.cs)에서 해당 ID를 포함하는 페이지를 찾아 바이트 시작 위치와 본문을 대조한다. [로그 표시 코드](../SerialMonitor.WinUI/ViewModels/LogViewModel.cs)는 RX 원본 바이트 유무와 TX 당시의 형식을 구분한다. 전체 이력을 복사하거나 조립 중인 RX를 강제로 완성하지 않는다.
4. 현재 선택과 요청 번호가 일치하면 [숫자 변환](../SerialMonitor.WinUI/Assets/xterm/hex-inspection.js)을 수행한다. 선택이 바뀌거나 실제 스크롤, 행 삭제, 포커스 이동, 탭·모드·폭 변경이 발생하면 이전 결과를 버린다. 자동 스크롤을 끄고 과거 행을 보고 있을 때 새 수신으로 같은 화면 위치의 스크롤 알림만 발생하면 유지한다.

## 확인용 입력

| 입력 HEX | 기대 결과 |
| --- | --- |
| `FF` | U8 255, I8 -1, BIN 11111111 |
| `FF 00` | 위 툴팁과 동일 |
| `00 00 80` | LE I24 -8388608, BE U24 128 |
| `00 00 80 3F` | LE Float32 1 |
| `7F 80 00 00`, `FF 80 00 00` | BE Float32 Infinity, -Infinity |
| `20 41 7E 7F 00` | ASCII `␠A~··`, 실수 없음 |
| `FF FF FF FF FF FF` | I48 -1, U48 281474976710655 |
| `00 00 00 00 00 00 80` | LE I56 -36028797018963968 |
| `00 00 00 00 00 00 00 80` | LE Float64 -0 |
| `FF FF FF FF FF FF FF FF` | U64 18446744073709551615, I64 -1, Float64 NaN |

## 회귀 검사

```powershell
dotnet test SerialMonitor.WinUI.Tests/SerialMonitor.WinUI.Tests.csproj -c Release --filter "FullyQualifiedName~HexSelectionTests|FullyQualifiedName~LogViewModelModeSwitchTests|FullyQualifiedName~LogViewModelSearchContentTests"
node --test scripts/test_hex_inspection.cjs scripts/test_log_navigation_terminal.cjs scripts/test_xterm_hex_reflow.mjs
node scripts/test_hex_selection_cases.cjs
node scripts/test_hex_selection_browser.cjs
node scripts/test_hex_selection_browser.cjs --color
node scripts/test_xterm_hex_interactions.cjs
```

[단위 검사](../SerialMonitor.WinUI.Tests/HexSelectionTests.cs)는 HEX·TXT 구별, 필터 변경, 잘린 이력, 조회 시 메모리 할당을 확인한다.
[브라우저 검사](../scripts/test_hex_selection_cases.cjs)는 자동 줄바꿈, 응답 순서 역전, 수신과 스크롤 경합을 포함한다.
실제 WinUI 검증에는 같은 샘플 바이트를 사용하고 길이와 시간차, 두 정수 값, 선택한 원문을 함께 확인한다.

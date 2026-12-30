# HEX 선택값 해석

HEX 로그 한 줄에서 확인할 바이트를 드래그하고 마우스를 놓는다. 자동 줄바꿈은 한 줄로 취급한다.
HEX 탭에서 보낸 TXT 명령, SYS, MARK, 잘린 미리보기, 아직 완성되지 않아 화면 이력에 반영되지 않은 부분은 해석하지 않는다.

**목표**　장비나 명령마다 필드 위치가 달라도 로그에서 관심 있는 바이트만 드래그해 부호, 바이트 순서, 실수 값을 바로 비교한다.

**구조**　마우스를 놓으면 WebView가 짧은 선택 한 건을 확인한다. WinUI가 현재 탭의 로그에서 실제 HEX 데이터인지 확인한 뒤 WebView가 기존 툴팁에 해석을 덧붙인다. 드래그와 대량 선택에는 새 요청을 보내지 않는다.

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

`RX < AA 55 03 FF 00 7E`에서 `FF 00`만 선택한다. 드래그 중에는 지금처럼 길이와 시간차만 보인다.
버튼을 놓으면 그 아래에 다음 값이 나타난다. 반대 방향으로 선택해도 바이트 순서는 화면 순서다.

```text
Len: 2
Δt: 0ms
HEX   FF 00      ASCII  ··
BIN   11111111 00000000
LE    U16 255    I16 255
BE    U16 65280  I16 -256
```

LE는 첫 바이트가 하위 바이트이고 BE는 첫 바이트가 상위 바이트다. U는 부호 없는 정수, I는 2의 보수로 읽은 부호 있는 정수다.
예를 들어 위의 두 바이트를 BE로 읽으면 `0xFF00`이다. 이를 16비트 부호 있는 정수로 해석하면 65280에서 65536을 뺀 값이 된다.

| 선택 범위 | 표시할 값 |
| --- | --- |
| 1바이트 | HEX, ASCII, 8자리 BIN, U8, I8. 순서 구분은 생략한다. |
| 2바이트 | HEX, ASCII, 바이트별 BIN과 위 예시의 두 가지 순서로 읽은 U16, I16 |
| 3~8바이트 | HEX, ASCII와 각 순서의 정수 값. 3바이트는 U24와 I24다. 4바이트일 때는 Float32, 8바이트일 때는 Float64도 함께 표시한다. |
| 그 외 | 기존 길이·시간차 표시를 유지한다. 긴 선택의 앞부분만 잘라 해석하지 않는다. |

- ASCII는 `21`~`7E`를 문자로, `20`을 `␠`로, 나머지를 `·`로 표시한다. 실수는 `-0`, `NaN`, `Infinity`, `-Infinity`를 구분한다.
- 한 로그 본문 안의 연속된 완전한 바이트만 허용한다. 양끝 구분 공백은 한 칸씩 무시한다. 시간, 방향 표시, 생략 기호가 섞이거나 열 선택이면 해석을 생략한다.
- 좁은 창에서는 자료형별로 줄을 나눈다. 화면을 벗어나면 BIN, ASCII 순으로 생략하고 그래도 들어가지 않으면 기존 표시만 남긴다. 숫자 중간을 자르지 않는다.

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

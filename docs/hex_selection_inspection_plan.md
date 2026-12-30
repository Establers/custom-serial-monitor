# HEX 선택값 해석 구현 계획

> 2026-12-30 · 설계 제안 · 앱에는 아직 적용하지 않았다.
> 구현 담당자는 `superpowers:executing-plans` 또는 `superpowers:subagent-driven-development`로 아래 체크리스트를 진행한다.

**목표**　장비나 명령마다 필드 위치가 달라도 로그에서 관심 있는 바이트만 드래그해 부호, 바이트 순서, 실수 값을 바로 비교한다.

**구조**　마우스를 놓으면 WebView가 짧은 선택 한 건을 확인한다. WinUI가 현재 탭의 로그에서 실제 HEX 데이터인지 확인한 뒤 WebView가 기존 툴팁에 해석을 덧붙인다. 드래그와 대량 선택에는 새 요청을 보내지 않는다.

**기술**　WinUI 3, C#, WebView2, 번들 xterm, JavaScript의 BigInt와 DataView를 사용한다.

**동작 명세**　아래 [사용 예와 표시 규칙](#사용-예와-표시-규칙)을 따른다. 현재 동작은 [HEX 선택 검증 기록](hex-selection-validation.md)에서 확인할 수 있다.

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

## 구현 순서

### 1. 실제 HEX 데이터인지 확인

[LogViewModel.cs](../SerialMonitor.WinUI/ViewModels/LogViewModel.cs)의 화면 행에는 본문 시작 위치와 방향이 있다.
[LogLine.cs](../SerialMonitor.WinUI/Models/LogLine.cs)의 `ContentMode`는 송신 당시 형식을 구분한다.
현재 xterm으로 보내는 OSC 777에는 행 ID와 시각만 있어 선택 문자열만으로는 TXT 송신을 가려낼 수 없다.

- [ ] `SerialMonitor.WinUI.Tests/HexSelectionTests.cs`를 만든다. 시각과 RX/TX 접두사를 숨기고 동일한 `41 42`를 HEX TX, TXT TX, SYS, MARK로 추가한다. `Assert.True(log.MatchesHexSelection(hexId, 0, "41 42"))`와 나머지 세 건의 `Assert.False`를 확인한다. SYS와 MARK는 접두사가 남으므로 각 행의 `PayloadStart`로 검사한다. RX와 EXT RX는 원본 바이트로 표시한 HEX인 경우 통과시킨다.
- [ ] 아래 C# 검사를 실행해 새 메서드가 없어 실패하는지 확인한다.
- [ ] `LogViewModel.cs`의 `VisibleLine`에 `bool IsHexPayload`를 추가한다. 실시간 추가와 필터 재구성 모두 HEX 표시 중 원본 바이트가 있는 RX 또는 HEX로 보낸 TX에만 설정한다. TXT로 보낸 값은 모양이 같아도 제외한다.
- [ ] [LogViewModel.VisibleHistory.cs](../SerialMonitor.WinUI/ViewModels/LogViewModel.VisibleHistory.cs)에 `internal bool MatchesHexSelection(long lineId, int start, string text)`를 LogViewModel 멤버로 추가한다. 페이지의 처음과 끝 ID로 대상 페이지를 찾아 해당 페이지 안에서만 행을 찾는다. `start`는 논리 행 첫 칸 기준 0부터 센다. `PayloadStart`부터 3칸 간격인 바이트 시작점인지, 1~8개의 두 자리 HEX가 한 칸씩 떨어져 있는지, `SearchText`의 해당 구간과 일치하는지 확인한다. 잘린 행이나 확인할 수 없는 범위는 거절한다.
- [ ] 접두사 안의 숫자, 만료된 ID, 필터 재적용, 부분 수신 중 아직 반영되지 않은 구간을 추가 검증한다. 전체 검색 스냅샷을 만들거나 선택을 위해 수신 중인 행을 강제 완성하지 않는다. 아래 검사가 모두 통과해야 한다.

```powershell
dotnet test SerialMonitor.WinUI.Tests/SerialMonitor.WinUI.Tests.csproj -c Release --filter "FullyQualifiedName~HexSelectionTests|FullyQualifiedName~LogViewModelModeSwitchTests|FullyQualifiedName~LogViewModelSearchContentTests"
```

### 2. 선택한 바이트를 숫자로 변환

- [ ] `scripts/test_hex_inspection.cjs`에 아래 입력별 기대값과 길이 0 및 9에서 `null`을 반환하는 검사를 작성한다. `node --test scripts/test_hex_inspection.cjs`로 새 모듈이 없어 실패하는지 확인한다.
- [ ] `SerialMonitor.WinUI/Assets/xterm/hex-inspection.js`에 `inspectHex(bytes: Uint8Array)`를 만든다. 1~8바이트 밖이면 `null`, 유효하면 `{ hex, ascii, binary, values }`를 반환한다. `values`의 각 항목은 `{ order, unsigned, signed, float }`이며 순서는 1바이트면 빈 문자열, 나머지는 LE와 BE다. 숫자는 문자열, 적용하지 않는 BIN과 실수는 `null`이다.
- [ ] 바이트를 BigInt로 누적하고 `BigInt.asIntN(8 * bytes.length, value)`로 부호를 적용한다. 실수는 선택 범위의 byteOffset과 byteLength를 반영한 DataView로 읽는다. 음수 0은 `Object.is`로 구분한다. 같은 Node 검사를 다시 실행해 전부 통과하는지 확인한다.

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

### 3. 툴팁 연결과 수신 중 검증

- [ ] [선택 동작 검사](../scripts/test_hex_selection_cases.cjs)에 WebView 응답을 지연하는 예를 추가한다. 짧은 선택 A, B 후 B 승인, A 승인 순으로 돌려주고 B 값만 남는지 확인한다. `node scripts/test_hex_selection_cases.cjs`로 현재 해석 행이 없어 실패하는지 확인한다.
- [ ] [log-navigation-terminal.js](../SerialMonitor.WinUI/Assets/xterm/log-navigation-terminal.js)에 `anchorAtRow(row)`를 추가한다. `indexAtRow`와 `rowAt`으로 `{ id, firstRow }`를 반환한다. 재배치 중이거나 원래 첫 행이 밀려난 경우 `null`을 반환한다. [행 위치 검사](../scripts/test_log_navigation_terminal.cjs)에 두 경우를 추가한다.
- [ ] [index.html](../SerialMonitor.WinUI/Assets/xterm/index.html)에서 새 모듈을 로드한다. HEX 로그에서 `pointerup`으로 끝난 작은 선택의 기존 `terminal.getSelection()` 결과를 길이 계산과 공유한다. 양끝 행 ID가 같고 자동 줄바꿈으로만 이어지면 첫 행부터의 셀 위치에 제거한 앞 공백 수를 더한다. 두 자리 HEX 1~8개에 맞는 후보만 요청한다.
- [ ] `{ type: "inspectHexSelection", requestId, lineId, start, text }`를 보낸다. 행 ID는 10진 문자열로, 양끝 공백을 뺀 본문은 최대 23자로 제한한다. [MainWindow.xaml.cs](../SerialMonitor.WinUI/MainWindow.xaml.cs)의 `OnXtermWebMessageReceived`에서는 현재 탭과 발신 WebView를 확인하고 검증 메서드에 전달한다. 응답은 `{ type: "hexSelectionResult", requestId, matched }`만 돌려준다.
- [ ] 승인된 현재 선택 한 건만 기존 `hexSelectionHint`에 표시한다. 새 선택, 스크롤, 화면 지우기, 포커스·탭·모드 변경, 폭 변경, 행 제거 시 요청을 무효화한다. 응답 시 같은 행 ID와 선택 좌표를 다시 확인한다. 응답이 없어도 길이와 시간차는 즉시 보인다.
- [ ] [hex-selection.js](../SerialMonitor.WinUI/Assets/xterm/hex-selection.js)의 대량 선택 경로는 그대로 둔다. 2,000행 또는 131,072칸을 초과하면 해석 요청 0건이어야 한다. 기존 검사에서 10만 행 및 64 KiB 선택, 복사·검색, 폭 변경, 수신 순서 검사를 모두 통과해야 한다.

```powershell
node --test scripts/test_hex_inspection.cjs scripts/test_log_navigation_terminal.cjs scripts/test_xterm_hex_reflow.mjs
node scripts/test_hex_selection_cases.cjs
node scripts/test_hex_selection_browser.cjs
node scripts/test_hex_selection_browser.cjs --color
node scripts/test_xterm_hex_interactions.cjs
```

- [ ] 실제 WinUI에서 같은 합성 로그로 변경 전후를 캡처한다. 역방향 선택, 바이트 중간 자동 줄바꿈, 일부만 선택한 바이트, 두 로그에 걸친 선택, 9바이트, Terminal, 고대비와 좁은 창을 확인한다. 연속 RX 중에도 기존 검사의 지연 한도와 원문 복사 결과가 유지되는지 기록한다.
- [ ] 위 검사를 통과한 기능과 테스트를 함께 검토한다. 이번 변경 경로만 지정해 `feat: inspect selected HEX values in the log tooltip`으로 커밋하고 전후 화면과 결과를 공유한다.

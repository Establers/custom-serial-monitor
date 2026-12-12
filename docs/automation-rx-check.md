# CLI와 MCP에서 RX Check 사용하기

대상 GUI의 `status` 응답에서 `supportedFeatures`에 `sequence-rx-check`가 있는지 확인하세요.
GUI와 자동화는 프로필에 저장된 시퀀스를 공유합니다. CLI의 `sequence save`와 MCP의
`serial_sequence_save`에는 아래처럼 소문자로 시작하는 JSON 필드를 사용합니다.
GUI의 `FormatVersion` 파일은 [GUI 불러오기 형식](https://github.com/Establers/custom-serial-monitor/blob/main/docs/sequence_authoring.md)을 따릅니다.

## 전송 없이 수신만 확인하기

다음 내용을 UTF-8 파일 `observe.json`으로 저장하세요. 이 시퀀스는 5초 안에
`READY`가 수신되면 바로 끝납니다. 수신되지 않으면 5초 후 `not_matched`가 기록됩니다.

```json
{
  "name": "준비 신호 확인",
  "repeatCount": 1,
  "steps": [
    {
      "kind": "rxCheck",
      "txMode": "text",
      "rxPattern": "READY",
      "delayAfterMs": 5000,
      "delayAfterMatchMs": 0
    }
  ]
}
```

아래의 인스턴스, 포트, 연결 세대는 현재 GUI의 상태값으로 바꾸세요. 저장과 조회는
장치로 데이터를 보내지 않습니다. 실행은 백그라운드에서 계속됩니다.

```powershell
.\tools\serialctl.exe sequence save --file observe.json --instance INSTANCE_ID
.\tools\serialctl.exe sequence get --name "준비 신호 확인" --instance INSTANCE_ID
.\tools\serialctl.exe sequence run --name "준비 신호 확인" --port COM7 --generation 3 --instance INSTANCE_ID
.\tools\serialctl.exe sequence status --run RUN_ID --instance INSTANCE_ID
```

MCP에서는 JSON 객체를 `serial_sequence_save`의 `sequence`에 넣고
`serial_sequence_start`에 `name`, `instanceId`, `port`, `sessionGeneration`을 전달하세요.
시작 응답이 끊기면 다시 실행하기 전에 `runId`를 생략하고 `serial_sequence_status`로
최근 실행을 조회하세요. 취소할 때는 `serial_sequence_cancel`에 정확한 `runId`를 지정합니다.

## TX 직후의 응답 확인하기

아래는 형식 예시입니다. 실행하면 첫 번째 단계가 실제로 바이트를 보냅니다.
장치에 맞는 명령과 패턴을 확인한 뒤 사용하세요.

```json
{
  "name": "HEX 응답 확인",
  "repeatCount": 1,
  "steps": [
    { "command": "AA 10", "txMode": "hex", "captureMs": 0, "delayAfterMs": 0 },
    { "kind": "rxCheck", "rxPattern": "AA 55 ?? 00", "delayAfterMs": 1000, "delayAfterMatchMs": 100 }
  ]
}
```

- TX는 기존처럼 `command`를 사용합니다. `kind`는 생략하거나 `tx`로 지정하세요.
  TX는 `captureMs`(기본 2,000ms)와 `delayAfterMs`(기본 300ms)를 순서대로 기다립니다.
  TX의 `expect`는 고정된 수집 구간에서 정확한 문자열이나 바이트만 확인합니다.
- RX 단계에는 `kind`와 `rxPattern`이 필요합니다. `command`, `lineEnding`, `captureMs`,
  `expect`를 함께 넣으면 거부됩니다. 패턴은 공백을 포함해 1~4,096자입니다.
- RX의 `txMode`를 생략하면 같은 회차의 직전 활성 TX 모드를 사용합니다.
  해당 TX가 없으면 실행 시작 시 GUI 모드를 사용합니다. `text`는 연결의 수신 인코딩으로
  대소문자를 구분합니다. `hex`에서 `??`는 한 바이트이며 고정 바이트가 하나 이상 필요합니다.
- 같은 회차의 직전 TX를 시작한 시점부터 수신한 바이트를 확인합니다. TX 대기 중의 빠른
  응답도 포함하며, 연속된 RX 단계들은 같은 응답을 각각 확인할 수 있습니다.
  직전 TX가 없는 RX 단계는 각 단계가 시작할 때부터 새로 확인합니다.
- RX의 `delayAfterMs`는 검사 대기 시간입니다. `delayAfterMatchMs`를 생략하면 일치해도
  끝까지 기다립니다. 값을 지정하면 일치 시 검사를 마치고 그만큼 기다립니다.
  0은 즉시 진행을 뜻합니다. 미일치 시 추가 대기나 재시도 없이 다음 단계로 넘어갑니다.
- 반복을 포함한 총 단계 수는 128개, 전체 `captureMs`, `delayAfterMs`,
  `delayAfterMatchMs` 합계는 600,000ms 이하여야 합니다. 정의 크기는 UTF-8로 48KiB까지입니다.

## 결과 확인과 덮어쓰기

`steps`의 RX 항목은 `sendStatus`가 `not_requested`입니다. `matchStatus`의
`matched`와 `not_matched`는 패턴의 일치 여부만 나타냅니다. 실행 중단이나 수신 누락 시에는
`inconclusive`가 될 수 있습니다. 연결이 바뀌거나 수신 오류가 발생하면 이후 TX를 중단합니다.

`rxStartOffset`부터 `rxEndOffset` 직전까지가 해당 단계의 원본 수신 범위입니다.
일치하면 `matchOffset`과 `matchLength`에 최초 일치의 시작 위치와 길이가 표시됩니다.
위치는 캡처 시작부터 센 바이트 단위입니다. `serial_read_capture`에서 `captureId`와
`format=hex`로 원본을 확인하세요.

`sequence get`은 활성 단계만 반환하며 상속된 모드를 구체적인 값으로 표시합니다.
기존 이름으로 교체하려면 `overwrite=true`가 필요합니다. 비활성 단계, 주석 등 GUI 전용 정보가
있거나 RX 단계 수를 줄이는 교체는 거부됩니다. GUI에서 편집하거나 새 이름으로 저장하세요.
TX에 붙어 있는 이전 `ResponseCheck`는 GUI에서 독립된 RX 단계로 변환한 뒤 사용하세요.

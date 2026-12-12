# CLI와 MCP에서 Modbus RTU 사용하기

먼저 `build`로 장치 ID·기능·주소 범위·값·CRC를 확인하세요. `build`와 `decode`는 GUI나 장치 없이 실행할 수 있습니다.
`read`와 `write`는 [실행 중인 GUI](ai_control.md)의 연결로 요청을 한 번 전송합니다.
`serialctl mcp --read-only`에서는 오프라인 도구 두 개만 사용할 수 있습니다.

| CLI | MCP | 입력 |
| --- | --- | --- |
| `modbus build` | `serial_modbus_build` | `unitId`, `function`, `address`와 기능별 입력 |
| `modbus decode` | `serial_modbus_decode` | CRC를 포함한 `requestHex`, `responseHex`와 선택 사항 `localEcho` |
| `modbus read` | `serial_modbus_read` | 읽기 요청과 `port` |
| `modbus write` | `serial_modbus_write` | 쓰기 요청과 `port`, `confirm: true`. FC5·6은 `localEcho` 필수 |

## 요청 생성과 응답 검증

```powershell
.\tools\serialctl.exe modbus build --unit 1 --function 3 --address 0 --quantity 2
.\tools\serialctl.exe modbus decode --request-hex 010300000002C40B --response-hex "01 03 04 00 FA 00 31 1B D6"
.\tools\serialctl.exe modbus build --unit 1 --function 16 --address 1 --values "10,258"
```

첫 요청의 `data.request.hex`는 `010300000002C40B`입니다. 끝의 `crcHex`는 전송 순서대로 하위 바이트부터 `C40B`입니다.
두 번째 명령은 장치 ID, 기능, 길이, CRC를 검사하고 `data.response.values`에 주소 0과 1의 값 `[250,49]`를 반환합니다.
응답에 읽기 시작 주소가 없으므로 원본 요청도 반드시 입력하세요. 쓰기 응답은 요청의 주소와 값 또는 개수를 검사합니다.

장치 ID(`--unit`, MCP `unitId`)는 1~247입니다. 브로드캐스트는 지원하지 않습니다. 숫자는 10진수로 입력하고,
주소는 장치 문서에서 확인한 **0 기준 전송 주소**를 사용하세요. 마지막 주소는 65535 이하여야 합니다.

| 기능 코드 `--function` | 대상 | 입력 |
| --- | --- | --- |
| 1, 2 | 코일, 이산 입력 읽기 | `--quantity` 1~2000 |
| 3, 4 | 보유 레지스터, 입력 레지스터 읽기 | `--quantity` 1~125 |
| 5, 6 | 코일, 레지스터 한 개 쓰기 | `--value` 각각 0 또는 1, 0~65535 |
| 15, 16 | 코일, 레지스터 여러 개 쓰기 | `--values` 주소 순으로 코일 1~1968개 또는 레지스터 1~123개 |

MCP에는 `quantity`, `value`를 정수로, `values`를 정수 배열로 전달합니다. 쓰기 값은 `data.request.values`에 표시됩니다.
읽기 결과는 코일·이산 입력은 비트별 0 또는 1, 레지스터는 부호 없는 16비트 정수입니다. 배율과 부호는 장치 문서에 따라 해석하세요.

## 연결된 장치에서 읽기와 쓰기

```powershell
.\tools\serialctl.exe status
.\tools\serialctl.exe modbus read --port COM7 --unit 1 --function 3 --address 0 --quantity 2 --generation 8 --request-id meter-read-001
```

예시의 포트와 `--generation`을 현재 연결의 `port`와 `sessionGeneration`으로 바꾸세요. GUI가 여러 개라면 `--instance`(`instanceId`)도 선택하세요.
`--duration-ms`(`durationMs`)는 전송 후 수신을 기록할 시간입니다. 기본값은 2000ms, 범위는 1~60000ms입니다.
다른 요청이나 로그가 섞이지 않는 버스에서 사용하세요. 수신 기록에 다른 프레임이나 잡음이 섞이면 단일 응답으로 검증할 수 없습니다.

쓰기는 `build` 결과와 변경 권한을 확인한 뒤에만 실행하세요. 예를 들어 위 FC16 예시를 실제로 전송하려면
`modbus build`를 `modbus write`로 바꾸고 현재 연결의 `--port`, `--generation`과 `--confirm true`를 추가합니다.
쓰기 확인 응답만으로 실제 장치 상태를 보장할 수 없습니다. 필요하면 장치가 지원하는 읽기로 결과를 별도 확인하세요.

일부 어댑터는 방금 보낸 바이트를 그대로 돌려줍니다. 이때 `--local-echo true`(`localEcho`)를 지정하면 요청과 정확히 일치하는
첫 복사본 한 개를 제거하고 남은 응답을 검사합니다. 오프라인 해석 시에도 `--response-hex`에 에코를 포함하세요.
에코가 없다고 확인했으면 `false`를 사용합니다. FC5·6은 정상 응답이 요청과 같아 전송 전에 이 설정이 필요합니다.
오프라인 해석에서 설정을 생략하면 에코와 구분할 수 없는 응답은 `modbus_ambiguous_response`로 표시됩니다.

## 실패했을 때

성공한 읽기에만 `data.response.values`가 있습니다. `modbus_exception`이면 `exceptionCode`와 `exceptionName`을,
`modbus_crc_error`이면 수신 `crcHex`와 계산한 `expectedCrcHex`를 비교하세요. `modbus_no_response`는 응답이 없고
`modbus_invalid_response`는 받은 바이트가 요청과 맞지 않는 경우입니다. `modbus_incomplete_capture`는 수신 기록을 온전히 검증할 수 없는 경우입니다.

장치 통신이 실패해도 반환된 `data.capture`와 `data.page`에서 전송 상태와 수신 원본을 확인하세요. 미리보기는 512바이트입니다.
`page.hasMore`가 참이면 `page.nextOffset`과 `capture.captureId`로 이후 페이지도 조회하세요.
응답을 잃었다면 전송 전에 지정한 고유한 `--request-id`(`requestId`)로 [저장된 캡처를 찾으세요](ai_control.md#응답-유실-후-캡처-복구).
전송 여부가 불확실한 쓰기를 자동으로 재시도하지 마세요.

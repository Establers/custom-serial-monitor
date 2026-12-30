# Windows와 Linux 자동화 지원표

Windows에서는 `serialctl` 뒤에, Linux에서는 `python3 -I "$HOME/.cache/serial-monitor-ssh/client-v2.py"` 뒤에
아래 명령을 붙입니다. 명령 열에는 대표 문법을 표시했습니다. 실제 인자는 `--help`와 MCP 입력 스키마를 확인하세요.
Linux에서는 먼저 `status`로 탭·포트·연결 번호를 확인한 후 명령 앞에 `--target "$TARGET"`을 붙입니다.
포트 교체와 재연결 뒤에는 새 상태를 확인해야 합니다.

- **읽기 전용** 열의 O는 Windows MCP에서 `--read-only`로 사용할 수 있는 도구입니다.
- **SSH 최소 권한**은 기본 조회, 송수신 허용, 항목 공유, 항목 공유와 송수신 허용, 탭 전체 제어로 구분합니다.
  항목 공유는 **룰·빠른 명령·이벤트 통계 공유**를 뜻합니다. 추가 옵션은 기본으로 꺼져 있습니다.
- **탭 전체 제어**는 다른 COM 포트로 연결할 수 있고 모든 도구를 제공합니다. GUI의 전체 제어 권한과
  공유 창의 명시적 허용이 모두 필요합니다. 다른 탭을 지정할 수 없습니다. 공유 중지 전까지 COM을 끊어도 유지됩니다.
- Linux CLI는 파일을 Linux에서 읽고 씁니다. Windows 경로를 전달하지 않습니다.
  실행·취소·오류 복구는 [SSH 공유 안내](ssh-serial-agent.md)와 [명령 안내](ai_control.md)를 참고하세요.

| MCP 도구 | Windows CLI | Linux CLI | 읽기 전용 | SSH 최소 권한 |
|---|---|---|---|---|
| `serial_get_capabilities` | `describe` | `describe` | O | 기본 |
| `serial_doctor` | `doctor` | `doctor` | O | 기본 |
| `serial_list_instances` | `instances` | `instances` | O | 기본 |
| `serial_get_status` | `status` | `status` | O | 기본 |
| `serial_list_captures` | `captures` | `captures` | O | 기본 |
| `serial_read_capture` | `read --capture` | `read --capture-id` | O | 기본 |
| `serial_capture_rx` | `capture` | `capture` | X | 송수신 |
| `serial_send_and_capture` | `request` | `request` | X | 송수신 |
| `serial_list_commands` | `quick list` | `quick list` | O | 항목 |
| `serial_rule_list` | `rule list` | `rule list` | O | 항목 |
| `serial_event_stats` | `events stats` | `events stats` | O | 항목 |
| `serial_rule_apply` | `rule apply` | `rule apply` | X | 항목+송수신 |
| `serial_command_apply` | `quick apply` | `quick apply` | X | 항목+송수신 |
| `serial_command_run` | `quick run` | `quick run` | X | 항목+송수신 |
| `serial_list_ports` | `ports` | `ports` | O | 전체 |
| `serial_connect` | `connect` | `connect` | X | 전체 |
| `serial_disconnect` | `disconnect` | `disconnect` | X | 전체 |
| `serial_configure` | `configure` | `configure` | X | 전체 |
| `serial_get_control_lines` | `lines` | `lines` | O | 전체 |
| `serial_set_control_line` | `lines --dtr` | `lines --dtr` | X | 전체 |
| `serial_set_mode` | `mode --set` | `mode --set` | X | 전체 |
| `serial_send` | `send` | `send` | X | 전체 |
| `serial_read_live` | `live --capture` | `live --capture-id` | O | 전체 |
| `serial_cancel_capture` | `cancel` | `cancel` | X | 전체 |
| `serial_export_report` | `export` | `export` | O | 전체 |
| `serial_sequence_list` | `sequence list` | `sequence list` | O | 전체 |
| `serial_sequence_get` | `sequence get` | `sequence get` | O | 전체 |
| `serial_sequence_save` | `sequence save` | `sequence save` | X | 전체 |
| `serial_sequence_delete` | `sequence delete` | `sequence delete` | X | 전체 |
| `serial_sequence_start` | `sequence run` | `sequence run` | X | 전체 |
| `serial_sequence_status` | `sequence status` | `sequence status` | O | 전체 |
| `serial_sequence_cancel` | `sequence cancel` | `sequence cancel` | X | 전체 |
| `serial_modbus_build` | `modbus build` | `modbus build` | O | 전체 |
| `serial_modbus_decode` | `modbus decode` | `modbus decode` | O | 전체 |
| `serial_modbus_read` | `modbus read` | `modbus read` | X | 전체 |
| `serial_modbus_write` | `modbus write` | `modbus write` | X | 전체 |

룰 목록과 이벤트 통계 응답은 두 CLI와 MCP에서 같은 출처를 표시한다.
`direction=rx`인 룰의 `rxSource`가 `device`이면 장치 전용, `external`이면 외부 프로그램 전용이다.
이 필드가 없는 RX 룰은 두 입력을 모두 검사한다. 앱에서 지정한 출처를 유지하려면
`rule update`에서 `--direction`을 생략한다. 출처 필드는 조회용이며 사용 권한은 기존과 같다.

## 기능을 추가하거나 변경할 때

1. 위 표와 Windows CLI 도움말을 함께 수정합니다. 새 도구가 장치에 송신하거나 저장 내용을 변경하는지 먼저 구분합니다.
2. Core 입력 검사와 권한, GUI의 대상 확인, CLI 매핑과 MCP 스키마, SSH 허용 목록 및 Linux 파서를 함께 확인합니다.
   도구 목록에만 추가하거나 실행 경로에서만 허용하면 안 됩니다. 오프라인 연산과 조회·송신을 구분합니다.
3. 탭·포트·연결 번호, 재연결, 권한 축소, 이전 연결의 캡처·실행 기록 차단, Windows 파일 경로 제거를 검증합니다.
   새 시리얼 전송 경로에 자동 재시도를 추가하지 않습니다.
4. 두 스킬 원본과 사용 예제를 갱신하고 `scripts/package_agent_plugin.ps1 -SyncOnly`로 두 플러그인을 동기화합니다.
   Linux 도우미나 스킬을 교체하면 기존 배포본의 LF 기준 해시를 먼저 등록합니다. 사용자 수정본은 보존합니다.
   플러그인 버전 변경과 공개 배포는 별도로 진행합니다.
5. 빌드 작업 폴더에서 솔루션 테스트와 `scripts/test_agent_plugin.ps1`, Linux의
   `python3 -IB scripts/test_ssh_linux_skill.py`, `python3 -IB scripts/test_ssh_serial_agent.py`를 실행합니다.
   Windows에서는 Release 빌드와 WSL Python 3, Windows Python의 asyncssh가 준비되어 있으면
   `python -B scripts/test_ssh_shared_library.py`로 로컬 SSH 서버와 모의 장치를 연결해 시험합니다.
   고객 계정이나 실물 COM 포트에 접속하지 않습니다.

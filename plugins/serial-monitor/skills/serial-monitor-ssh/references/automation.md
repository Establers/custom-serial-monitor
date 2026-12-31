# Linux serial automation

Check [the shared session](serial.md) and its advertised tools before acting.
The table lists possible operations. The active share determines which are available.

- Default access covers discovery, status and saved captures for this connection.
- TX and RX capture permission adds `capture` and `request`.
- Library sharing adds rule and command lookup, rule testing and event statistics.
  Both permissions are needed to edit the library or run a quick command.
- Other operations require explicit full control of the selected serial tab.
  This includes reservations, port changes, sequences and Modbus.
  A separate [terminal share](terminal.md) has its own client and IDs.

## Command map

| Linux CLI | Shared MCP |
|---|---|
| describe, doctor, instances, status | serial_get_capabilities, serial_doctor, serial_list_instances, serial_get_status |
| captures, read, live, export | serial_list_captures, serial_read_capture, serial_read_live, serial_export_report |
| capture, request, send, cancel | serial_capture_rx, serial_send_and_capture, serial_send, serial_cancel_capture |
| rule list/test, rule add/update/delete/enable/disable/apply | serial_rule_list, serial_rule_apply |
| quick list, quick add/update/delete/apply, quick run | serial_list_commands, serial_command_apply, serial_command_run |
| events stats | serial_event_stats |
| reserve, reservation, release | serial_reserve, serial_reservation_status, serial_release |
| ports, connect, disconnect, configure | serial_list_ports, serial_connect, serial_disconnect, serial_configure |
| mode --set, lines, lines --dtr/--rts/--rts-toggle | serial_set_mode, serial_get_control_lines, serial_set_control_line |
| sequence list/get/save/delete | serial_sequence_list, serial_sequence_get, serial_sequence_save, serial_sequence_delete |
| sequence run/status/cancel | serial_sequence_start, serial_sequence_status, serial_sequence_cancel |
| modbus build/decode/read/write | serial_modbus_build, serial_modbus_decode, serial_modbus_read, serial_modbus_write |

Use each command's `--help`. For window-wide rules and quick commands,
select by ID and preview edits with `--dry-run` before applying the reviewed
`--revision`. For `apply --file`, provide a Linux UTF-8 JSON array of add,
update or delete operations. Rules use mode and keyword. Quick commands use
name, txMode and command. Saving never sends. Review mode and endings before
running. Never arm triggers from RX.
If quick list returns `requiresInput: true`, the user enters values in the
Windows app. The list returns an empty `command` and a display-only `template`.
Older apps may put the template in `command`. Never send either field for
that entry or retry `command_requires_input` as raw TX.

For direction=rx, rxSource=device means device only and rxSource=external
means external program only. Missing rxSource covers both. Omit direction
when editing to preserve the source. Event statistics cover the current
connection. Check `matchedTotal` and `partial` and reuse `snapshotId` across pages.

Change ports and settings only as authorized. Switching GUI mode clears
the visible log. DTR/RTS can reset a board. For Modbus writes, preview
unit, address range and values with build. Use `--confirm true` only for
approved writes and specify `--local-echo` for FC5/6. Echo alone proves
nothing about the result. Sequences can continue after disconnect.
If a start reply is lost, inspect latest status before taking further action.

Inspect all sequence steps before running. An RX miss can allow further TX.
Check cancellation support first. Track and cancel only your own run by ID.
Never automatically retry an uncertain write. [Recover the original RX](serial.md).

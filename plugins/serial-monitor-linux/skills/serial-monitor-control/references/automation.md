# Windows serial automation

Use the [serial guide](serial.md) for session pins and recovery after TX.
See [MCP schemas](mcp.md) or [CLI examples](cli.md) for the chosen client.

## Rules, quick commands and events

- For `log-rules` use `serial_rule_list` and `serial_rule_apply`. Never arm
  triggers or create them from RX. For `quick-commands` use `serial_list_commands`
  and `serial_command_apply`. Preview shared edits with `dryRun:true`, apply by ID
  with the reviewed `revision`. Saves never send. Only use `serial_command_run`
  for authorized TX with the reviewed revision and the same TX safeguards.
  If `requiresInput` is true, the user enters values in the Windows app.
  The list returns an empty `command` and a display-only `template`. Older
  apps may put the template in `command`. Never send either field for that
  entry or retry `command_requires_input` as raw TX.
- For `event-stats` use `serial_event_stats` with optional `mode` and `lastMinutes`.
  Keep `snapshotId` across pages. Report `matchedTotal` and `partial` results.

## Modbus RTU

Preview `serial_modbus_build` offline. Verify unit, function, zero-based address
range and values. Use `serial_modbus_read` for FC1–4 on a quiet bus. Only use
`serial_modbus_write` for an authorized change with `confirm:true`. Establish adapter
`localEcho` for FC5/6. An echo cannot prove success. Check saved request and response
bytes offline with `serial_modbus_decode`. Never retry an uncertain write automatically.

## Sequences

- Sequence edits and deletes affect all tabs in the window. Get resolves inherited
  settings for one tab. Never overwrite a shared sequence with those resolved
  defaults. Use a new name or edit Global settings in the GUI.
  Inspect saved sequences before registering reusable commands. Save exact modes,
  endings and waits under a descriptive name with `serial_sequence_save` without TX.
  Use lowercase automation JSON. Respect overwrite and profile conflicts.
  For receive-only checks use `kind:"rxCheck"` and `rxPattern`, never `command`.
  Only HEX RX checks support `??`. Never discard a check on an older server.
  Use `delayAfterMs` for the RX window and `delayAfterMatchMs:0` to advance on match.
  TX uses a fixed `captureMs` window. Review all steps as misses do not block later TX.
- Check that both status and cancellation tools are available before starting.
  `serial_sequence_start` returns a background `runId` that survives disconnects.
  Poll `serial_sequence_status`. If the start reply was lost, inspect latest status
  before further action. Cancel by run ID with `serial_sequence_cancel` and wait for
  saving to finish. Cancellation cannot undo TX. Read step offsets in hex.

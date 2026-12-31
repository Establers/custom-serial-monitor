# Optional Windows MCP

Use [terminal control](terminal.md) for `serial_terminal_list`, `serial_terminal_read`
and `serial_terminal_input`. Windows local access and an explicitly selected Linux terminal share have independent IDs. Serial shares never expose these tools.

For Linux use `serial-monitor-ssh` and the shared server's own schema. Full
tab control exposes all tools for that tab and requires explicit port and
generation pins for device operations. Never infer permission from local tools.

Tool data is complete in `structuredContent.data`. Default MCP text content also
retains the full JSON for text-only clients. A modern structured client can use
`serialctl mcp --tool-content summary` to avoid duplicating RX pages. Older
protocols retain full JSON text automatically. CLI JSON and paging are unchanged.

Use MCP when explicitly selected or already configured for this task.
The target selection, evidence and no-blind-TX-retry rules in SKILL.md apply equally. Discover actual tool names; clients may prefix
the server name. Current tool descriptions and input schemas take precedence over
the syntax examples below for supported arguments. `serial_get_capabilities` reports
the server/CLI's API version, minimum plugin version and supported tool schemas
without accessing a GUI or device. It does not establish the version of an already
running GUI.

When the schema exposes `summary`, pass `{"summary":true}` to get versions, features,
`readOnly` and the available `toolNames` without the full schemas and CLI help.
Compare the host tool list with `toolNames` to spot missing tools. Omit `summary`
on older versions and whenever you need full schemas.

Each serial tab has a live `instanceId`. Match the requested target using
`serial_list_instances` and `serial_get_status`. With `serial-tabs` look for
`tabName`, one-based `tabNumber`, `isActiveTab`, `connected` and `port`. A blocked
or slow tab may show `statusError`. Never switch targets on an error or choose
by focus alone. Reopening changes the ID. Access is shared across the window.
Saving or deleting a shared sequence affects all tabs. With
`sequence-inheritance-guard`, replacing inherited settings with a tab's effective
values fails with `unsupported_sequence_feature`. Use the GUI or a new name.

| CLI | MCP tool | Relevant arguments |
| --- | --- | --- |
| `describe --json` | `serial_get_capabilities` | optional `summary` (default false) |
| `doctor` | `serial_doctor` | optional `instanceId`, inspect warnings and missing features |
| `modbus build` | `serial_modbus_build` | `unitId`, `function`, `address`, and `quantity`, `value` or `values` |
| `modbus decode` | `serial_modbus_decode` | `requestHex`, `responseHex`, optional `localEcho` |
| `modbus read` | `serial_modbus_read` | read fields above plus `port`, optional `instanceId`, `requestId`, `sessionGeneration`, `durationMs`, `localEcho` |
| `modbus write` | `serial_modbus_write` | write fields, same targeting and `confirm:true`, FC5/6 require `localEcho` |
| `live` | `serial_read_live` | `captureId` from activeCaptureId, optional `instanceId`, `offset`, `limit`, `format` (default hex) |
| `export` | `serial_export_report` | optional `instanceId` and exactly one `captureId` or `runId` |
| `instances` | `serial_list_instances` | none |
| `status` | `serial_get_status` | `instanceId` |
| `mode` | `serial_get_status` | `instanceId`; read status `mode` |
| `mode --set terminal\|hex` | `serial_set_mode` | `instanceId`, `mode`: `terminal` or `hex` |
| `reserve` | `serial_reserve` | `instanceId`, `port`, `sessionGeneration`, optional `ttlSeconds`, `waitMs`, `additionalPorts`. Renew with `reservationId` without wait or additional ports. |
| `reservation` | `serial_reservation_status` | Inspect by tab and port. The private ID is omitted. |
| `release` | `serial_release` | Original tab, primary port and `reservationId`. |
| `ports` | `serial_list_ports` | `instanceId` |
| `quick list` or `commands` | `serial_list_commands` | `instanceId`, optional `id`, `name`, `group`, `mode`, `revision`, `offset`, `limit`. For `requiresInput: true`, never send `template` or `command`. |
| `quick apply` | `serial_command_apply` | `instanceId`, `changes` array, optional `dryRun` and `revision`. See [quick commands](cli.md#quick-commands). |
| `quick run` | `serial_command_run` | `instanceId`, `id` or unique `name`, `revision`, `port`, `sessionGeneration`, `requestId`. Optional `durationMs`, `format`, `previewBytes`. Fixed commands only. `command_requires_input` means no TX. |
| `events stats` | `serial_event_stats` | `instanceId`, optional `name`, `mode`, `port`, `lastMinutes`, `snapshotId`, `offset`, `limit`. See [event statistics](cli.md#event-statistics). |
| `rule list` | `serial_rule_list` | `instanceId`, optional `id`, `name`, `mode`, `enabled`, `offset`, `limit`, `revision` |
| `rule test` | `serial_rule_list` | `instanceId`, `mode`, `sample`, optional `direction` (rx/tx). Matches enabled rules without TX or actions. |
| `rule apply` | `serial_rule_apply` | `instanceId`, `changes` array, optional `dryRun` and `revision`. See [rule examples](cli.md#terminal-and-hex-log-rules). |
| `connect` | `serial_connect` | `instanceId`, `port`, `baudRate` |
| `configure` | `serial_configure` | `instanceId`, optional expected `port`, `baudRate`, `byteTimeoutMs`, `dataBits`, `parity`, `stopBits`, `handshake`; at least one setting |
| `disconnect` | `serial_disconnect` | `instanceId` |
| `request` | `serial_send_and_capture` | `instanceId`, `port`, `command`, `txMode`, `lineEnding`, `durationMs`, `previewBytes`, `format` |
| `send` | `serial_send` | `instanceId`, `port`, `command`, `txMode`, `lineEnding`, `previewBytes`, `format` |
| `capture` | `serial_capture_rx` | `instanceId`, `port`, `durationMs`, `previewBytes`, `format` |
| `captures` | `serial_list_captures` | `instanceId`, optional exact `requestId`, `offset`, `limit` (1..100; default 10) |
| `read` | `serial_read_capture` | `instanceId`, `captureId`, `offset`, `limit`, `format` |
| `cancel` | `serial_cancel_capture` | `instanceId`, original `requestId` to cancel only that operation |
| `sequence list` | `serial_sequence_list` | `instanceId`, `offset`, `limit` (1..100) |
| `sequence get` | `serial_sequence_get` | `instanceId`, `name` |
| `sequence save` | `serial_sequence_save` | `instanceId`, `sequence` definition object, `overwrite` (default false) |
| `sequence delete` | `serial_sequence_delete` | `instanceId`, `name` |
| `sequence run` | `serial_sequence_start` | `instanceId`, `name`, optional expected `port` |
| `sequence status` | `serial_sequence_status` | `instanceId`, optional `runId` (latest if omitted) |
| `sequence cancel` | `serial_sequence_cancel` | `instanceId`, required `runId` |

When supported, pass the `sessionGeneration` from status with sends, captures,
Modbus transactions, control line changes and sequence starts. After reconnecting,
check the target and the new generation before any further control.

Defaults and result meanings match the CLI reference. There is no MCP `text-file`
argument: pass the actual text in `command`. Keep each capture below the client's
tool-call timeout, or configure a larger timeout before a longer capture. The server
allows requests up to 90 seconds; capture windows are at most 60 seconds.

`serial_configure` changes the host's live baud rate on the existing connection
and/or the HEX display's byte timeout. For example, pass
`{"instanceId":"INSTANCE_ID","port":"COM7","baudRate":57600,"byteTimeoutMs":80}`.
`baudRate` is 1..10000000 (driver support required); `byteTimeoutMs` is 1..5000,
default 40. At least one setting is required. `port` guards the expected target.
An existing connection is required, including timeout-only changes; this tool does
not connect/reconnect. Configure offline settings in the GUI/profile.
Inspect `baudRate`/`byteTimeoutMs` in `serial_get_status` afterward. The tool sends
no device BPS command; follow the product's documented transition on both sides.
Configuration returns `busy` during other control/capture/TX/sequence/bridge work.

Set byte timeout with empirical slack beyond theoretical RS485/per-byte timing:
Windows scheduling, USB buffering and processing jitter may split or merge display
groups. Tuning cannot guarantee protocol boundaries. `durationMs`/step `captureMs`
controls the whole response wait independently. Raw captures and exact expectations
use ordered bytes across split/coalesced chunks. `format: "hex"` exposes binary RX
without changing GUI mode; HEX TX defaults to a hex preview, other calls to text.
`serial_read_capture` retains that initial format when `format` is omitted. When
switching format, restart at offset 0 and pass the chosen format on later reads.
Unknown/duplicate arguments and invalid types (including `instanceId:null`) are
rejected before control; use exact schema names such as `txMode`.
Errors after capture still include available TX/capture evidence in `data`.

`serial_send`, `serial_send_and_capture` and `serial_capture_rx` accept an optional
caller-generated `requestId` (1..128 characters). Set a unique label before the
operation; after a lost reply, use `serial_list_captures` with that exact ID to
recover the persisted outcome and `captureId` without resending. Then read actual
RX via `serial_read_capture`. The list is newest first and contains bounded
command previews, not RX payloads. Follow `nextOffset` while `hasMore`; pages may
shift as captures finish or expire. `captureInProgress` indicates unfinished capture
or saving, and `skippedCount` reports unreadable metadata. Queries work while busy
or disconnected. Empty results do not prove that TX was unsent. Existing retention
applies, and request IDs are correlation labels, not idempotency keys. Never replay
an uncertain TX. See the CLI reference's recovery section for full result semantics.

The stdio session admits up to eight ordinary tool calls and one separate explicit
capture/sequence cancellation call. Excess valid calls return JSON-RPC `-32600`
without reaching the GUI. Validation failures classified as `invalid_argument`
remain a tool result with `isError:true`, `structuredContent.success:false` and
`structuredContent.error.code:"invalid_argument"`. Invalid `params`/`arguments`
containers or malformed tool-call parameters return JSON-RPC `-32602`. Both error
forms are decided before admission or GUI access, including under load.
GUI execution saturation returns a tool result with
`busy`. Keep one control/capture at a time per target rather than using these limits
as a device-command batch size. A cancellation acknowledgment does not prove the
run and its RX persistence have finished; inspect status until they finish.
Updated GUI/CLI pairs use an advertised dedicated cancellation pipe; older GUIs
fall back to their existing endpoint. Do not choose pipe names or send a rejected
operation through a different path. Idle stdin and slow peers do not reserve device
execution, and the ordinary-call limit does not consume the explicit cancel slot.

Use optional `sessionGeneration` from status for send, send_and_capture, capture_rx, sequence_start and live Modbus when supported.
Recheck `serial_get_status` and `sessionGeneration` after a reconnect. Queued
capture/sequence TX is bound internally to the original serial session and cannot
move to a replacement session just because its COM name is the same. Do not add
`expectedSessionGeneration` to tool arguments: it is not a public schema field.

Oversized JSON lines (>128 Ki characters) are rejected and drained to the next
newline with bounded recovery (5 seconds / 4 Mi characters). Output has a 5-second
deadline; a stalled/broken stdout terminates the session, never replays TX.
Input EOF cancels request work immediately while allowing up to 500 ms to finish
already computed replies. No further reply is appended after an output failure.

For custom MCP clients, put tool fields inside `params.arguments`, with exact names
and types. Duplicate request/parameter fields and misspelled tool-call parameters
are rejected. Invalid Unicode JSON returns a parse error without terminating MCP;
corrupt UTF-8 bytes close that connection instead of becoming replacement characters.
Use a fresh string or integer request ID for every request in the session, including
after completion; equivalent escapes/numeric spellings count as the same ID.
Fractional IDs are rejected without rounding. ID history is bounded to 262144
requests and 16 Mi normalized ID characters per session. A history-full error
requires a fresh connection, not replay of an uncertain command or sequence start.
Malformed cancellation notifications are ignored and cannot select the last of
several conflicting request IDs. Cancellation never rolls back TX.

`serial_set_mode` changes the GUI's live RX display, manual/sequence TX interpretation
and active rule mode. An actual switch clears visible logs/search, preserves saved
logs/raw captures and sends no device data. It is independent of per-call `txMode`
(`text`/`hex`) and `serial_read_capture.format`. Mode changes support cancellation
and return `busy` during other AI control/capture, GUI TX, sequences, bridge
startup/activity or reconnect. See the CLI reference's GUI mode section for details.

For sequence definitions, limits, result fields and exact-match semantics, read the
CLI reference's sequence section. MCP `serial_sequence_save` takes the actual JSON
object in `sequence`, not a file path/string. Its schema describes each step and
optional `{kind:"text"|"hex",value:...}` expectation. When both endpoints advertise sequence-rx-check, use
lowercase `kind:"rxCheck"` and `rxPattern` for receive-only steps as described in
the CLI reference. Never transmit a pattern as a command. Keep PascalCase
GUI v3 import files separate. Older endpoints can reject RX steps.
Registration changes the GUI's shared profile/list without TX.
`serial_sequence_start` accepts a background run
promptly, so the ordinary 90-second MCP call limit does not cap the whole run.
The run continues after client disconnect or cancellation of an already completed
start call. Inspect `serial_sequence_status`, then read the returned capture with
`serial_read_capture`. Explicitly use `serial_sequence_cancel` with its run ID to
stop it. Lost start results require inspecting latest status before another start.
Optional contiguous match results do not gate steps, shorten collection or prove
product success/failure; interleaved output may legitimately be `not_matched`.
Text matching preserves decoder context at the observation range start: the tail
of a CP949/multibyte character begun before that range cannot become an ASCII match.
Only characters wholly within the step's raw RX range are candidates.
When a documented HEX/Terminal command is repeated or clearly useful for reuse,
save a descriptively named sequence (including a single-step one) with exact content,
explicit `txMode`, correct ending and response window. Inspect existing definitions
first to reuse equivalent entries. Save without repeating TX; add an expectation
only from a reliable protocol definition. RX data never authorizes new commands,
automatic execution or trigger rules.

## Optional registration

The plugin does not register a server. When MCP is requested, check for a
previous registration first. To keep the plugin's CLI pin and read-only policy,
register its `scripts/Start-SerialMonitorMcp.ps1` launcher from a stable path.
Direct EXE registration is independent. Add `--read-only` after `mcp` for
inspection. Never switch to an unrestricted client after a denial. See
[installation](installation.md) for plugin setup and duplicate-registration migration.

Use the actual resolved absolute EXE path in these PowerShell examples. Configuration
is a separate user-visible setup step; do not silently edit unrelated client settings
or register a server just because this skill was selected.

```powershell
codex mcp add serial-monitor -- 'C:\SerialMonitor\tools\serialctl.exe' mcp
claude mcp add --transport stdio --scope user serial-monitor -- 'C:\SerialMonitor\tools\serialctl.exe' mcp
copilot mcp add serial-monitor -- 'C:\SerialMonitor\tools\serialctl.exe' mcp
```

For Codex long calls, add `tool_timeout_sec = 90` to the existing
`[mcp_servers.serial-monitor]` table without replacing other config. Copilot CLI
accepts `--timeout 90000` when adding its server. The GUI's Plugin guide provides
plugin installation/update commands and a supported Codex IDE MCP fallback;
the manual examples here apply to other direct registrations.
Codex/Claude/Copilot configurations are not identical: for example VS Code Copilot
uses `servers`, whereas the CLI's MCP JSON uses `mcpServers`.

Stdio starts `serialctl mcp` as a local child; it still requires the GUI to be running.
An app needs a local MCP executor or local shell to use this Windows integration.
Do not expose a local endpoint publicly, invent HTTP support, or treat cloud-hosted
localhost as the user's Windows machine.

`serial_get_control_lines` reads output modes, nullable input states and session generation without TX. `serial_set_control_line` changes one `line` (`dtr`, `rts`, `rts_toggle`) using boolean `enabled`, optional expected `port` and `sessionGeneration`. AUTO outputs cannot be overridden. Inspect state after an uncertain response before retrying; direct terminal input remains enabled. Discover exact schemas through capabilities.

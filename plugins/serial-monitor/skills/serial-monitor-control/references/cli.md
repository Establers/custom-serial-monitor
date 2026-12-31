# CLI contract

In a plugin install set `$SkillRoot` to this skill's directory. In the examples
below, replace the leading `serialctl` with `& $cli` in PowerShell.

```powershell
$pluginRoot = Split-Path -Parent (Split-Path -Parent $SkillRoot)
$cli = Join-Path $pluginRoot 'scripts\Invoke-SerialCtl.ps1'
& $cli describe --json
& $cli instances
```

The wrapper applies the plugin's path and read-only settings to each call.
If the CLI lacks `read-only-cli` and read-only is required, stop and use the
supported read-only MCP launcher for a new task or update the CLI.
Never fall back to an unrestricted binary. Standalone skill installations
resolve their own executable with [Find-SerialCtl.ps1](../scripts/Find-SerialCtl.ps1).
Use `serialctl --read-only COMMAND` for explicit CLI inspection on supported builds.

For a running Windows terminal use [terminal list, read and input](terminal.md).
The serial port verbs below apply to separate serial tabs.

## Device reservations

Use these as individual argv examples in the agent's development cycle. Bind
TAB and PORT to the verified target. Refresh GEN from status after each
connection change. Read RID from the successful reserve response's
`data.reservationId`. Never print or commit it. ID values labeled BOOT_ID,
TEXT_ID and HEX_ID must be distinct, new request IDs.

```text
serialctl status --instance TAB
serialctl reserve --instance TAB --port PORT --generation GEN --ttl-seconds 120 --wait-ms 5000
serialctl reservation --instance TAB --port PORT --generation GEN
serialctl reserve --instance TAB --port PORT --generation GEN --reservation-id RID --ttl-seconds 120
```

Add `--also COM8,COM9` only on initial acquisition for an atomic group.
Use `--reservation-id RID` on changes, TX, captures and cancellations. TTL
is 1..3600 seconds and acquisition wait is 0..60000 ms. Start cleanup handling
as soon as the lease is acquired. Follow the project instructions for flashing.
For a separate probe, a passive capture can run during reset. For a shared
UART, use `disconnect --instance TAB --reservation-id RID` before handing the
port to the programmer, then `connect --instance TAB --port PORT --baud BAUD
--reservation-id RID` if appropriate. Recheck status and board identity.

Choose the applicable call with the actual window, payload and ending. Use
argument arrays, preserving leading and trailing spaces. Capture blocks until
the window ends. Wait for completion before a request.

```text
serialctl capture --instance TAB --port PORT --generation GEN --reservation-id RID --request-id BOOT_ID --duration-ms 5000
serialctl request --instance TAB --port PORT --generation GEN --reservation-id RID --request-id TEXT_ID --text=COMMAND --ending crlf --duration-ms 2000
serialctl request --instance TAB --port PORT --generation GEN --reservation-id RID --request-id HEX_ID --hex HEX_BYTES --ending none --format hex --duration-ms 2000
```

In finally, finish your work and release on the original tab and primary port.
Verify `data.released`. Never retry an uncertain TX on lease expiry.

```text
serialctl release --instance TAB --port PORT --generation GEN --reservation-id RID
```

## Newer endpoints

Run `doctor [--instance ID]` to compare CLI and GUI features, versions and warnings.
Use `status.busyReason` for active work. With session-guard, pass `--generation N`
from status on send/request/capture, sequence run, modbus read/write.
Use `captures --request-id ID` for activeCaptureId and matching saved records.
Use `live --capture CAPTURE_ID --offset 0 --format hex`, following page.nextOffset
in that format until both captureInProgress and page.hasMore are false. On
capture_pending, poll again at the same offset. Inspect the final saved capture.
Scope cancellation with `cancel --request-id ID`. Use `export --run RUN_ID` or
`export --capture CAPTURE_ID` for a JSON summary with original file references.
Optional `--out FILE` creates a new file. The report does not embed raw RX.
Use `mcp --read-only` for inspection and offline operations.

## Quick commands

Require `quick-commands` on both endpoints. Use the selected Windows tab's
`--instance` throughout. `quick list` and `commands` are equivalent. Filter by
`--group`, `--id`, `--name` or effective `--mode terminal|hex`. Use `--offset`
and `--limit 1..100`, following `nextOffset` with the original `--revision`.

```powershell
& $cli quick list --instance $instance
& $cli quick add --instance $instance --name Status --text 'status' --ending crlf --group Lab --dry-run
& $cli quick update --instance $instance --id $id --rename Packet --hex 'AA 55' --shortcut Ctrl+1 --dry-run
& $cli quick delete --instance $instance --id $id --dry-run
& $cli quick apply --instance $instance --file commands.json --dry-run
```

The UTF-8 file is the MCP `changes` array, 1..200 entries up to 96 KiB.

```json
[
  {"op":"add","name":"Status","command":"status","txMode":"text","lineEnding":"crlf","group":"Lab"},
  {"op":"add","name":"Packet","command":"00 AA FF","txMode":"hex"}
]
```

Use add, update and delete in one batch. Select an existing command once by
stable ID or unique name. Update only supplied settings. Use `rename` to change
a name, and empty group/shortcut to clear (`--group=`, `--shortcut=`). Exact
duplicates are skipped. Review previews, then omit dry-run and supply the
reviewed revision. Edits are shared across the window. They never send.

Pair `command` with `txMode`. Text or `--text-file` preserves whitespace and
uses `global` (tab ending) by default on creation. Select none/cr/lf/crlf
explicitly when known. HEX never appends an ending. Check `storedTxMode`
and `storedLineEnding` for inherited settings, `txMode` and `lineEnding` for
effective values. Global commands can have different effective bytes on each tab.

For entries with `requiresInput: true`, use the Windows app. The list keeps
the display-only `template` separate and returns an empty `command`. Do not
replay either field, even if an older app populated `command`. Command edits
preserve the existing variable setting. New CLI entries are literal.

For authorized fixed commands only, inspect the payload, ID and revision in a fresh list,
then use `quick run --instance ID --id COMMAND_ID --revision REV --port PORT
--generation N --request-id UNIQUE`. This sends once and captures RX using
the same options and recovery rules as request. Recheck the list on conflict.

## Event statistics

Use `events stats --instance ID --mode terminal --name Alarm --last-minutes 10`
or `events stats --instance ID --mode hex --port COM7`. All filters are optional.
This read-only call never changes mode or resets the tab's Events counters.
Follow `nextOffset` with `--snapshot` and the returned `snapshotId`. A new
query or a GUI statistics reset invalidates the previous snapshot.

Use `matchedTotal` for filtered hits and `total` for all hits in the period.
Default counts are cumulative. Windows of 1..1440 minutes use the latest 65,536
timestamped samples. Report partial results, dropped inputs and ungrouped hits.
HEX counts non-overlapping matches. Equal HEX timestamps yield no extra interval.
Intervals exclude reconnects and input gaps. Missing intervals are unknown.
Direction is the rule's configured direction. Only event-enabled rules contribute.

## Terminal and HEX log rules

Require `log-rules` in both `describe` and the selected tab's `status`. These
examples use local Windows control. For Linux use the SSH skill with library
or full tab access. Local listing works read-only. Writes and previews require
full control. No local serial connection, mode switch or TX is needed.

```powershell
& $cli rule list --instance $instance --mode hex --limit 50
& $cli rule test --instance $instance --mode hex --sample '00 AA 55 FF' --direction rx
& $cli rule test --instance $instance --mode terminal --sample 'WARN temperature high'
& $cli rule add --instance $instance --mode terminal --name Alarm --keyword 'WARN|FAULT' --regex true --foreground Red
& $cli rule update --instance $instance --name Alarm --event true --direction rx --filter true
& $cli rule disable --instance $instance --name Alarm
& $cli rule enable --instance $instance --name Alarm
& $cli rule delete --instance $instance --id $ruleId --dry-run
& $cli rule apply --instance $instance --file rules.json --dry-run
& $cli rule apply --instance $instance --file rules.json --revision $reviewedRevision
```

For RX rules, `rule list` and `events stats` return `rxSource` when scoped to `device` or
`external`. With no source field, RX covers both inputs. Omit `--direction`
on updates to keep the source selected in the app.

Follow `nextOffset` while `hasMore`. Filter by `--mode`, `--enabled`, `--name` or
`--id`. Prefer the stable ID to a name. Update and delete take exactly one ID
or unique name (case-insensitive across modes). Use `--rename` to change a name.
Use lowercase true/false for CLI switches, and JSON booleans in files.

The file is a UTF-8 array of 1..200 changes, up to 96 KiB. MCP uses the same array
as `changes`. This example assumes the named rules already exist for the last two edits.

```json
[
  {"op":"add","name":"Fault","mode":"terminal","keyword":"ERROR","event":true},
  {"op":"add","name":"Header","mode":"hex","keyword":"AA 55","foreground":"Cyan"},
  {"op":"update","name":"Alarm","highlight":false,"caseSensitive":true},
  {"op":"delete","name":"Obsolete"}
]
```

Add requires `mode` and `keyword`. Terminal retains whitespace and allows `regex`.
HEX uses literal bytes. No wildcards. Settings use camelCase in JSON and
kebab-case flags (`--case-sensitive`, `--cooldown-seconds`) in the CLI.
Definitions, including `direction` (rx/tx/both), `priority`, `foreground`,
`background` (none to clear), `cooldownSeconds` (5..86400) and `triggerSequence`
(empty to unlink), are shared. Deletions are shared too. New rules supply defaults
to all tabs. On updates, `enabled`, `caseSensitive`, `event`, `highlight`, `filter`,
`tray`, `sound` and `popup` affect only the target tab. A new linked rule defaults
to disabled. Shared edits disarm RX triggers. Only the user can arm them in the GUI.

Target each original rule at most once. Unspecified settings survive updates.
Identical additions are skipped. Review `results` and the counts on dry run.
Pass its `revision` to guard against intervening changes. On `rule_conflict`,
`profile_conflict` or a lost response, inspect the rules again before acting.

## Modbus RTU

```powershell
& $cli modbus build --unit 1 --function 3 --address 0 --quantity 1
& $cli modbus decode --request-hex 010300000001840A --response-hex 010302002A399B
```

These offline examples generate the CRC and verify a reply containing 42.
Use decimal unit 1..247 and zero-based address 0..65535. For authorized live
requests replace build with read or write and include `--instance`, `--port`,
`--generation`, a unique `--request-id` and a suitable `--duration-ms` (1..60000).
FC1/2 read 1..2000 bits and FC3/4 read 1..125 words via `--quantity`.
FC5/6 write one bit or word with `--value` and require `--local-echo true|false`.
FC15/16 use comma-separated `--values` (up to 1968 bits or 123 words).
All writes require `--confirm true`. Verify the intended values first using build.
Reject ambiguous RX. A failed decode can still mean a write occurred.


Examples below use PowerShell. Resolve the skill's actual directory and executable
once; pass arguments as separate arguments, not a generated shell command string.

```powershell
$cli = powershell -NoProfile -ExecutionPolicy Bypass -File '<skill-directory>/scripts/Find-SerialCtl.ps1'
& $cli describe --json
& $cli instances
# Set $instance to the actual instanceId from the response, after choosing the target.
& $cli status --instance $instance
& $cli mode --instance $instance
& $cli ports --instance $instance
& $cli commands --instance $instance
& $cli connect --port COM7 --baud 115200 --instance $instance
& $cli configure --port COM7 --baud 57600 --byte-timeout-ms 60 --instance $instance
& $cli request --port COM7 --instance $instance --text 'status' --ending crlf --duration-ms 2000 --preview-bytes 4096
& $cli request --port COM7 --instance $instance --hex 'AA 01 FF' --duration-ms 1000 --preview-bytes 4096 --format hex
& $cli capture --port COM7 --instance $instance --duration-ms 1000 --preview-bytes 4096
& $cli captures --instance $instance --limit 10
& $cli read --instance $instance --capture $captureId --offset $nextOffset --limit 4096
& $cli read --instance $instance --capture $captureId --offset 0 --limit 4096 --format hex
```

`describe` (optionally `--json`) returns the standard `success`/`data` JSON envelope
without opening a GUI connection or COM port. `data` includes `schemaVersion`,
`controlApiVersion`, `cliVersion`, `minimumPluginVersion`, `features`, and current
MCP tool definitions in `tools`. Use it to discover the installed CLI's capabilities
before relying on a new feature. Its result describes the CLI/server, not the version
of a separately running GUI. For older CLIs that have no `describe`, inspect `help`
and stay within its documented commands.

`instances` lists every serial tab. With `serial-tabs`, readable tabs include
`tabName`, one-based `tabNumber`, `isActiveTab`, `connected`, `port`, `baudRate` and
`mode`. A disconnected tab can still have a selected port. Blocked or slow tabs
may have `statusError` and older versions may only show IDs and pipe details.
Names can be empty or duplicated and tabs can move. Recheck `status --instance`
and pin that ID. A reopened tab has a new ID. On `port_in_use`, check the owning
tab's status instead of changing its connection.

COM7 and `status` are syntax examples, not a device specification. Use actual target
values and documented commands. `connect` reuses a matching connection and rejects
replacing another target. `disconnect` explicitly closes the GUI's connection.
`send` writes once without waiting; use `request` for response inspection.
`cancel` stops the current capture. Both accept `--instance`.

For a command containing quotes, dollar signs, backticks or newlines, create a
UTF-8 file with a file-writing tool, then:

```powershell
& $cli request --instance $instance --port COM7 --text-file '<absolute-command-file>' --ending none --duration-ms 2000 --preview-bytes 4096
```

The file is read as data, never evaluated as PowerShell. It must contain 1..16384
characters. Newlines in the file remain; do not accidentally append a second ending.
Plain text TX is UTF-8. Valid endings are `none`, `cr`, `lf`, `crlf` (default).
HEX ignores ending selection. Capture duration is 0..60000 ms (default 2000).
Preview size is 4..65536 bytes, default 16384. It changes only the first returned page.
`send`, `request` and `capture` accept `--format text|hex` for that page. HEX TX
defaults to a hex preview; otherwise the default is text. `read --format` remains
independent; omitting it retains the initial capture preview format. Keep raw and
decoded-text offsets separate. When switching format, restart at offset 0 and
specify that format for every subsequent page.

Unknown/misplaced options, missing values and duplicate options are rejected before
control. Use `--text=VALUE` for literal text beginning with `--`, or use a text file.
`commands --offset 0 --limit 100` returns bounded pages. Follow `nextOffset` while
`hasMore=true`; the serialized byte budget can return fewer entries than the limit.
Command contents are never truncated. Errors after TX still preserve available
`data.capture`, `sendStatus` and RX pages; never infer an unsent TX from exit code 1.
Drain stdout while the CLI runs, or redirect it to a file: output has a 5-second
deadline. A partial output failure exits 1 with stderr diagnostics and never appends
another JSON response or replays TX. `gui_connect_timeout` specifically means the
3-second GUI connection deadline expired before any request/TX was sent.
The GUI bounds ordinary connections (64) separately from ordinary execution (8).
Idle input/slow response connections expire after 5 seconds. Updated GUI discovery
advertises an optional `controlPipeName`: updated CLI/MCP route only `cancel_capture`
and `sequence_cancel` through this separate endpoint (4 connections, 1-second input
and output deadlines). Both endpoints share one cancellation execution slot.
Thus ordinary connection saturation does not block cancellation. Other operations
are rejected on the control pipe. Execution overload returns `busy` without queuing TX.
Each MCP stdio session also reserves one cancellation call independently of its
eight ordinary calls, so the same session can stop a run while those calls wait.
Calls exceeding either MCP budget retain the JSON-RPC `-32600` error and never reach the GUI.
Older GUIs without that field and older clients use the ordinary pipe; cancellation
protection under connection saturation requires both GUI and CLI updates. The bounded
control endpoint can itself saturate; this is not an unlimited admission guarantee.
Use that GUI's AI/sequence stop if remote cancellation cannot be admitted.
Only pre-request connection probes are repeated; transmitted requests are never retried.

## Recover a lost capture reply

Before an intended `send`, `request` or `capture`, generate a unique correlation
label and pass `--request-id ID` (1..128 characters). If its response is lost, query
`captures --instance INSTANCE_ID --request-id ID` instead of sending again.
Without an ID, `captures` still lists retained metadata newest first. Use port,
session generation, timestamps and command preview to distinguish candidates;
do not assume the latest capture belongs to the current task.

`data.captures` contains bounded summaries with `captureId`, `requestId`,
TX/capture outcomes, byte counts and `commandPreview` (at most 160 characters,
with `commandTruncated:true` when shortened). Read the selected capture with
`read --capture CAPTURE_ID` for the complete metadata, command and RX pages.
`--offset`/`--limit` default to 0/10; limit is 1..100. Follow `nextOffset` while
`hasMore`, remembering that completing/pruned captures can shift offset pages.

Queries do not reserve/control the serial connection and work while busy or
disconnected. `captureInProgress:true` means persistence may still be pending.
Only fully published metadata is listed; `skippedCount` reports unreadable records.
Existing bounded retention applies (normally 32 recent captures, with size limits
and pinned-file exceptions). No matches never prove that TX was unsent: the result
may be pending, pruned, unavailable, or on another GUI. Request IDs are correlation
labels, not idempotency keys; reusing an ID does not prevent a second TX. Never
replay an uncertain command. Both CLI and GUI must support capture recovery.

## Live baud rate and byte timeout

```powershell
& $cli status --instance $instance
& $cli configure --port COM7 --baud 57600 --instance $instance
& $cli configure --port COM7 --byte-timeout-ms 80 --instance $instance
& $cli configure --port COM7 --baud 115200 --byte-timeout-ms 40 --instance $instance
```

The baud/timeout options are `--baud` (1..10000000 BPS) and `--byte-timeout-ms`
(1..5000 ms). At least one supported setting is required; live framing options
are described below. Custom baud rates are allowed if the device/driver supports them;
an unsupported rate fails. The current `status` includes `baudRate` and
`byteTimeoutMs`. Changing BPS updates the host's existing serial handle/session;
it does not transmit a device configuration command. Use the documented product
procedure to coordinate both sides and verify actual RX after the transition.
An optional `--port` asserts the expected target, rather than changing ports.
The operation requires an existing connection, including timeout-only changes;
it does not connect/reconnect. Use the GUI/profile to configure offline settings.
Configuration is exclusive and returns `busy` during capture, TX, sequences,
bridge activity or another control operation. Let that work finish first.

Byte timeout changes the live HEX display's idle-gap grouping (automatic: 4 ms at 115200 bps, 6 ms at 9600 bps, 8N1).
It does not set the total response wait; `--duration-ms`/step `captureMs` do that.
Theoretical per-byte or RS485 gap calculations do not include Windows/USB adapter
buffering and scheduling/processing jitter. Start with empirical slack and observe
the actual device: increase the value for unintended splits, or reduce it cautiously
for merged exchanges. No timeout guarantees protocol packet boundaries; validate
headers, lengths and CRC/checksum from the product specification when required.
Raw captures preserve ordered bytes and expectation matching ignores receive chunk
and display-group boundaries, including split responses or multiple packets in a
single chunk. Responses arriving after the chosen capture window remain outside
that step's evidence.

## GUI Terminal / HEX mode

`status` and `mode` query the current GUI state; the status `mode` field is
`terminal` or `hex`. To change it for the selected GUI:

```powershell
& $cli mode --set hex --instance $instance
& $cli mode --set terminal --instance $instance
```

Terminal displays decoded text in a terminal; HEX displays original bytes in
hexadecimal. The setting also changes GUI manual/sequence TX interpretation and
the active rule mode. An actual mode switch clears visible logs and search results;
saved logs and raw RX captures remain intact. It neither connects nor sends data.

This setting does not determine an automation command's TX format: `--text` and
`--text-file` still send text in either GUI mode, and `--hex` still sends exact bytes.
Likewise `read --format hex` selects a capture page format, without changing the GUI.

Mode changes acquire exclusive control and return `busy` during AI control/capture,
GUI TX, sequences, bridge startup/activity, reconnect or another busy operation.
Let that work finish before changing the mode; mode requests support cancellation.
Use a GUI and CLI build that supports mode control.

## Register and run sequences

Use the same registered sequences as the GUI; `save`/`delete` persist its shared
profile and do not send device commands. Save one UTF-8 JSON definition (not a GUI
profile wrapper or PascalCase GUI import file) in a task-local file. Syntax example only; replace command and
expectation from the actual device specification:

The lowercase `name`/`repeatCount`/`steps` schema supports TX with fixed
`captureMs` and literal `expect`. With `sequence-rx-check`, a receive-only step is
`{"kind":"rxCheck","rxPattern":"AA ?? 55","txMode":"hex","delayAfterMs":1000,"delayAfterMatchMs":0}`.
The optional mode inherits the preceding enabled TX or the initial GUI mode.
Only RX Check accepts wildcards. Omit delayAfterMatchMs to wait the full window.
It can match bytes from the preceding TX in the same repeat, including immediate RX.
Total waits include post-match delays. Use captureMs=0 on TX to begin the next
step without the default 2-second wait. Disabled steps are omitted from snapshots.
Do not overwrite definitions containing GUI-only metadata or drop RX checks.

For GUI RX Check authoring, produce a separate GUI import object with
`FormatVersion:3`, `Name`, `RepeatCount`, `Steps`, and `Kind:Tx|RxCheck` on each row.
TX uses nonempty `CommandText`. RX requires `CommandText:""`, `RxPattern`,
`LineEndingMode:"None"`, and `DelayAfterMs` (0..7200000) as its check window.
By default RX waits the full window. Optional RX-only `DelayAfterMatchMs`
(0..7200000) advances that many ms after a match, immediately for zero.
A miss adds no delay. RX `TxMode:null` inherits the preceding enabled TX
mode in the same repeat, or the main mode. HEX RX patterns may use `??` for one
byte and must contain a fixed byte. Never pass this GUI file to automation save;
have the user import it through the GUI. TX-only GUI import files remain v1.

Register repeated/frequently used commands even when the sequence has only one
step. Choose an informative name such as a device/model plus the operation, inspect
existing definitions to avoid duplicates, and set explicit `txMode` for reusable
Terminal or HEX commands. Registration preserves content without replaying TX.

```json
{
  "name": "Device status check",
  "repeatCount": 1,
  "steps": [
    {
      "name": "Read status",
      "command": "status",
      "txMode": "text",
      "lineEnding": "crlf",
      "captureMs": 2000,
      "delayAfterMs": 300,
      "expect": { "kind": "text", "value": "abcd" }
    }
  ]
}
```

For a HEX packet, a step uses the same fields with explicit bytes and no ending:

```json
{
  "name": "Read protocol status",
  "command": "AA 01 FF",
  "txMode": "hex",
  "lineEnding": "none",
  "captureMs": 2000,
  "delayAfterMs": 300,
  "expect": { "kind": "hex", "value": "AA 81 00" }
}
```

These bytes are syntax examples, not valid commands/ACKs for an arbitrary device.
Use complete packets from the actual protocol, including its required CRC/checksum.
Omit `expect` if the protocol does not define a reliable literal response.

```powershell
& $cli sequence save --file '<absolute-sequence-json>' --instance $instance
& $cli sequence list --offset 0 --limit 100 --instance $instance
& $cli sequence get --name 'Device status check' --instance $instance
& $cli sequence run --name 'Device status check' --port COM7 --instance $instance
# Set $runId from the accepted start result, then inspect the same run.
& $cli sequence status --run $runId --instance $instance
& $cli sequence cancel --run $runId --instance $instance
& $cli sequence delete --name 'Device status check' --instance $instance
```

`list` returns metadata pages with `hasMore`/`nextOffset` (limit 1..100, default 100).
`get` returns enabled steps with the selected tab's defaults resolved. It omits
GUI annotations and rejects oversized definitions. Saving or deleting affects
every tab in the window. Replacement requires `--overwrite true` and may be
rejected by `sequence-inheritance-guard` to preserve Global settings.
Successful registration/deletion returns `persisted: true` after the
profile save. Registration itself grants no permission to run unrelated commands.

`run` returns a background `runId` promptly. **An accepted run continues after its
CLI/MCP request or client disconnects.** Normal `cancel` and MCP request cancellation
do not stop an accepted sequence. Use `sequence cancel --run $runId`, then inspect
status until execution and RX persistence finish. Omit `--run` from status to read
the latest run; if a start result is lost, inspect this before starting again.

Run state is `running`, `completed`, `canceled` or `failed`. `stepIndex` is zero-based
(-1 before the first step). Results retain each step's `sendStatus`, raw
`rxStartOffset`/`rxEndOffset`, `matchStatus`, and the whole-run `capture` once
available. Use its `captureId` with `read` to inspect all RX in bounded pages. Step
offsets refer to raw bytes: use `--format hex` for those offsets, never reuse them
as decoded text offsets. Read-only status does not wait for the complete run.

All steps validate before TX. Required root fields are `name`, `repeatCount`, `steps`.
Limits: definition <=48 KiB UTF-8 JSON; name 1..128 characters; 1..128 steps;
repeatCount 1..128; steps*repeatCount <=128;
command 1..16384 characters; optional step name <=128. Each `captureMs`/`delayAfterMs`
is 0..60000 / 0..600000 respectively (defaults 2000/300);
total sum(captureMs+delayAfterMs)*repeatCount <=600000
ms. Default `txMode` is `text` and `lineEnding` is `crlf`; HEX sends exact bytes.
New automation registrations are limited to 1000. Full-run capture is bounded to 64
MiB of raw RX. GUI mode does not change these explicit per-step TX modes.

`expect` is optional. `{kind:"text",value:"abcd"}` compares exact contiguous
characters decoded with the GUI's RX encoding. Decoder state survives split reads;
CP949 trail bytes cannot match standalone ASCII characters, including when a step
starts partway through a character. Decoder context before the observation range
only identifies that boundary; characters beginning before the range cannot match.
Invalid encoding data breaks a text match. Unrepresentable literals are rejected
before TX. Matching is case-sensitive.
`{kind:"hex",value:"AA 01 FF"}` searches exact contiguous bytes directly.
Value length is 1..4096 characters. It is never regex, fuzzy matching or subsequence
reconstruction. Results are `matched`, `not_matched`, `not_requested` or
`inconclusive`; capture gaps cannot establish a complete verdict. `ab12c3d4` is not
an exact match for `abcd`, but interleaving can be normal. Read the actual RX and
protocol before product judgment. A contiguous literal can cross receive chunks or
display groups and can occur among multiple coalesced packets. It cannot cross the
step's raw-byte observation range; extend `captureMs` for late responses.
A match never ends `captureMs` early, and a miss
does not skip later steps. Transport/capture failures and cancellation can stop
the run; uncertain TX is never retried. Expectations are evaluated only by CLI/MCP
automation runs, not when the GUI manually runs a sequence.

## Result and paging

Data commands print JSON. Exit 0 indicates successful handling and a complete capture
when present. Exit 1 can still return `data.capture` and `data.page` with useful RX:

```json
{
  "success": true,
  "data": {
    "capture": {
      "captureId": "a real 32-character capture ID",
      "sendStatus": "sent",
      "captureStatus": "completed",
      "receivedBytes": 52000,
      "storedBytes": 52000,
      "droppedBytes": 0,
      "rxGapDetected": false,
      "rawFile": "absolute .bin path",
      "textFile": "absolute UTF-8 .txt path"
    },
    "page": {
      "captureId": "the same capture ID",
      "format": "text",
      "text": "actual RX text",
      "nextOffset": 4096,
      "hasMore": true
    }
  }
}
```

Use real values returned by the CLI, not the illustrative JSON above. Additional
metadata includes target settings, receive session, UTC start/end, serial errors,
and original command/mode. `sendStatus` is `not_requested`, `not_sent`, `sent`, or
`unknown`. `captureStatus` can be `completed`, `canceled`, `disconnected`, `rx_gap`,
`size_limit`, `write_error`, or `send_error`. Error results include `error.code` and
`error.message`; inspect retained capture data before deciding next steps.

`read` returns `{capture, page}` under `data` too. Offset is a byte offset in the
selected text or raw file. Follow returned `nextOffset` instead of adding the limit:
UTF-8 pages stop at complete character boundaries. Keep text and hex cursors separate.
Capture reads preserve CR/LF and streaming decoder state. A partial character at
capture start can decode imperfectly; raw `.bin` / hex remains byte-exact.

The shell's output limit can truncate JSON before the agent sees it. Use a small
preview/page, sufficient shell output budget, or redirect stdout to a task-local file
and read that file in bounded pieces. A lost/truncated result never justifies resending.

## Recovery

| Code/status | Action |
| --- | --- |
| `gui_not_running` | Have the updated Windows GUI started; do not open COM directly. |
| `instance_required` | Inspect instances/status and choose the intended GUI. |
| `instance_not_found` | Re-discover the target; its launch ID changed. |
| `already_connected`, `connection_mismatch`, `port_mismatch` | Inspect actual target; do not send to a different device. |
| `busy` | Inspect/wait for current work within task scope. |
| `gui_connect_timeout` | The selected GUI pipe could not be reached before the connection deadline; this call did not submit a request. Re-discover the intended GUI and inspect its state; do not replay a different uncertain TX. |
| `profile_conflict` | Another window changed the same sequence, or a safe comparison baseline is unavailable. Preserve the file, review/reload the latest profile and resolve the conflict. Do not blindly overwrite, retry or disconnect an active device to reload. |
| `unsupported_sequence_feature` | A shared definition may inherit mode or line ending per tab. Get resolves those values. Edit Global settings in the GUI or save a new name. Never remove checks or turn patterns into TX. |
| `canceled`, `disconnected`, `rx_gap`, `size_limit`, `write_error` | Inspect partial data/sendStatus. Product judgement may be uncertain. |
| `capture_not_found` | Retained capture expired or belongs to another instance; use a returned file path if available. |

Collection is independent of GUI pause/filter/Terminal/HEX display. Limits are 64 MiB
raw RX per capture, 1024 pending chunks/8 MiB queue. Retention normally keeps up to
32 captures per launch with a 512 MiB cleanup threshold; pinned files are skipped.

`status.sessionGeneration` identifies the current serial receive session. A same-name
COM reconnect creates a new session. Capture and sequence TX remain bound to their
original session through dispatch and native write; reconnects stop that work rather
than redirecting it to the replacement connection. Inspect partial capture evidence
and current status after `disconnected`, `send_error` or a session-change message.
Session binding is internal: do not invent an `expectedSessionGeneration` public
CLI option or MCP argument.

Cancellation uses a separate bounded control path when the GUI advertises one.
Both GUI and CLI must be updated for this protection under ordinary connection
saturation. Older GUIs use their existing pipe. Cancellation is still bounded;
it can return `busy` or a connection timeout. Inspect the accepted run/capture
instead of opening another endpoint or automatically resending a device command.


## Control-line status and live framing

`lines` reads DTR/RTS driver modes and CTS/DSR/DCD/RI input states without TX.
Unavailable inputs are null, not OFF; these are snapshots and can miss pulses.
Read the advertised capabilities first: this requires `serial-control-lines`.

```powershell
& $cli lines --instance $instance
& $cli lines --dtr on --port COM7 --generation 123 --instance $instance
& $cli lines --rts off --port COM7 --instance $instance
& $cli lines --rts-toggle on --port COM7 --instance $instance
& $cli configure --baud 57600 --data-bits 7 --parity even --stop-bits 2 --handshake none --instance $instance
```

Use actual port/instance/session values. Change one output per `lines` command.
`--generation` is optional and pins the generation returned by `lines`/`status`.
AUTO outputs belong to hardware handshake and cannot be changed manually; RTS
TX Toggle owns RTS until disabled. A DTR/RTS transition can reset a wired board.
After a failure or uncertain response, read the actual state before deciding on
any retry. Direct terminal input stays enabled during these serialized changes.

With `live-serial-framing`, `configure` also accepts `--data-bits` (5..8),
`--parity` (none/odd/even/mark/space), `--stop-bits` (1/1.5/2) and `--handshake`
(none/xon/rts/dtr/rtsxon/dtrxon/dtrrts/dtrrtsxon). At least one setting is required.
The GUI has the same live setting controls. Driver changes are read back and
rolled back on failure; an unverified restore faults the connection. Supported data/stop-bit combinations depend on the driver and are verified by
readback rather than rejected through an extra application rule.
Selecting RTS handshake disables TX Toggle. Coordinate settings with the peer.

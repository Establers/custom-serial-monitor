# Known Limitations

This file tracks current intentional limits and validation gaps.

## Search

- Search is limited to the current visible/retained in-memory log buffer.
- Search does not scan full serial log files yet.
- Search Results uses manual refresh by default to avoid flicker and unstable
  selection while logs are appending.
- Each search is a snapshot of the retained buffer. Newly appended lines appear
  after Enter or Refresh, and very old results can become stale after trimming.
- Search Results groups repeated occurrences into one row per matching log line
  and materializes at most 1,000 lines per page. Prev/Next pages through the
  full snapshot while F3/Shift+F3 still navigates every occurrence.
- Select the match counter to jump to an individual occurrence across all
  pages. Select the page counter to browse a different group of lines without
  moving the current match. The last page's forward control refreshes to the
  newest page. The separate refresh control preserves the current match.
- For a literal two-digit byte search, the preview can fold four or more
  consecutive identical hits in a space-separated hex dump. For example,
  `A5 ×17` represents one run. The count at the right totals all hits on that
  line. The original bytes, tooltip, regex searches and match offsets are unchanged.
- A result row builds a short preview first. Its tooltip and accessibility name
  use the full payload when the list displays that row. Changing the timestamp
  format with log timestamps hidden preserves the search and scroll position.
  Showing timestamps again applies the last chosen format.
- Regex matches with zero character length, such as `^`, `$`, or a standalone
  lookaround, are excluded because they have no selectable or highlightable
  range. Anchored expressions that consume text, such as `^WARN`, are supported.

## Settings Apply Behavior

- Some settings apply immediately.
- Serial settings that are unsafe during an active connection require reconnect.
- Terminal/HEX mode and HEX timeout changes apply inside the receive pipeline
  without disconnecting the active COM port.
- Switching Terminal/HEX clears visible log history and search results. Existing
  file logs are preserved and active file logging continues. Changing only the
  HEX timeout does not clear history.
- Some UI/log settings apply on the next app start or next new log file.
- Apply hints in Settings should be treated as the source of truth for when a
  setting takes effect.

## Automatic Reconnect

- Automatic reconnect starts only after an established real COM connection
  enters the faulted state because of an unexpected read or write failure.
- It retries the same COM port name after 1, 2, 5, and then repeated 10 second
  delays. It does not follow a device by USB VID/PID/serial number if Windows
  assigns a different COM number.
- Manual Disconnect, `Cancel Reconnect`, disabling the setting, and application
  shutdown cancel the retry loop. `MOCK` is intentionally excluded.
- Active file logging and event detection continue across reconnect attempts.
  A stopped bridge must be restarted manually.
- With automatic reconnect enabled, a [GUI sequence](sequence_authoring.md)
  waits for the connection and resumes at the first unfinished step. A TX that
  failed during disconnection may be retried even if the device received it.
  Use **Stop** to cancel the sequence while it waits. [CLI/MCP runs](automation-rx-check.md)
  stop further transmissions when the connection changes.

## Hardware Validation

- MOCK and mock stress mode exercise the app pipeline, but they do not replace
  real hardware validation.
- Real COM long-running 72-hour validation is still pending.
- Real-device disconnect/reconnect behavior still needs coverage across common
  USB-UART adapters and Windows driver states.
- The opt-in COM0COM soak test runs for the number of hours in
  `SERIAL_COM0COM_SOAK_HOURS` when `SERIAL_COM0COM_SOAK_TEST=1`; run it for at
  least `72` before treating a build as hardware-ready.

## HEX RX Bus Utilization

- The top `RX BUSY / IDLE` meter is a rolling receive-timing estimate and is
  visible only in HEX mode.
- `PEAK` is the highest fixed one-second bucket inside the same rolling
  60-second window, not an all-time maximum. It is unavailable during the first
  minute after a measurement reset.
- RS-485 does not standardize a utilization averaging window; 60 seconds is the
  application's monitoring convention.
- It uses the applied baud, data bits, parity, and stop bits. It does not inspect
  or decode the proprietary packet protocol.
- Busy includes one complete character of silence after each observed RX burst;
  only subsequent silence counts as IDLE. This threshold is independent of the
  HEX display grouping timeout. USB/driver batching can hide gaps inside a chunk.
- Local TX is intentionally not added, although adapter echo can reappear as RX.
  `IDLE` means usable silence after RX idle qualification, rather than proven
  electrical bus idle. Exceeding timing queue or history limits merges gaps
  conservatively and is reported in the meter tooltip.
- Collisions, framing/parity errors, overruns, and bytes lost below the Windows
  API can make the estimate lower than actual physical wire activity.
- Clearing the visible log in HEX mode intentionally restarts the measurement
  window.

## COM Bridge

- The first bridge implementation supports one app-side virtual COM port and
  one external application on the opposite side of its virtual pair.
- Bridged data bytes are unchanged, but modem-control line forwarding
  (DTR/RTS/CTS/DSR), BREAK propagation, and multiple virtual outputs are not
  implemented yet.
- During an active bridge, raw transport is prioritized over parsing. Under
  extreme overload, parser/file/event/UI records may be incomplete and the
  bridge-priority parser-drop counters must be checked. With Bridge OFF, the
  original awaited RX pipeline is used unchanged.
- Virtual-to-device Terminal bridge logs group adjacent read chunks until a
  short idle boundary, 50 ms grouping deadline, or 64 KiB size limit. Continuous
  input therefore emits logs without waiting for idle. Multibyte decoding is
  preserved across display groups; a keyword split across records is not
  guaranteed to match as a single rule. These are display, not packet boundaries.
  Bridge log queue/drop/decode counters are reported separately; these logging
  conditions never change the forwarded bytes.
- In HEX mode, device-to-virtual chunks inside the active HEX idle timeout are
  coalesced and normally issued as one virtual-COM write matching the xterm
  packet line boundary. The writer waits for the smaller of the active timeout
  and its 100 ms maximum latency. Terminal mode retains immediate raw-chunk
  forwarding. Continuous HEX traffic is emitted at least every 100 ms and is
  also split at 1 MiB, preserving both bounded delivery latency and bounded
  memory.
- A single virtual-COM write still cannot require another process to receive the
  data in one `Read` call; Windows and the virtual-port driver expose a byte
  stream. Coalescing substantially reduces incidental splits but protocol-level
  framing remains the only absolute packet-boundary guarantee.
- Queue overflow intentionally faults the bridge instead of continuing with a
  silently incomplete byte stream. It does not disconnect the physical device.
- HEX bridge display records are capped at 256 bytes and 50 ms maximum latency.
  Event, highlight, and view-filter matching is record-local, so a HEX pattern
  split across two display records does not match. Physical byte forwarding
  remains immediate and unchanged.
- com0com or another virtual-port driver must be installed and configured
  separately. The application does not install or manage kernel drivers.

## Logging

- Serial logs are plain text; raw bytes received in HEX mode are written as
  byte-exact hexadecimal text.
- Raw binary `.bin` logging is not offered.
- Event detection and bounded context capture do not create a separate event log
  file.
- Optional log file names apply the next time you click **Start Logging**.
  Existing files keep their names.

## Command Workflows

- Sequences run enabled steps in order. TX sends a command. RX Check looks
  for a literal text or HEX pattern in received data. In HEX, `??` matches
  any single byte.
- A missing match does not trigger a retry or a branch. The sequence proceeds
  to the next step. See [sequence examples and timing](sequence_authoring.md).
- Command parameter templates are intentionally not implemented yet.

## UI Scope

- The UI is optimized for dense engineering use.
- It is not designed as a touch-first interface.
- Compact controls depend heavily on tooltips and the Help tab for
  discoverability.
- Very small windows can reduce comfort even when controls remain usable.

## Event Processing

- Event detection is keyword/rule based.
- Rule `Mode` is exclusive: an enabled Terminal rule is inactive in HEX mode,
  and an enabled HEX rule is inactive in Terminal mode. Terminal rules match
  decoded text; HEX rules match raw bytes.
- Events groups matches by COM port name and rule condition. Different devices
  using the same port name share counts until reset. Reconnecting or losing
  detector input breaks interval measurement without deleting previous samples.
  Use Search for retained lines and file logging for longer runs.
- The first 1,024 distinct port and rule combinations get individual rows.
  Further combinations contribute to the total and overflow count until reset.
- MARK/session lines are not RX data and should not create events.

## Direct Terminal Input

- Direct input is an opt-in, session-only choice labeled **Console input** in
  Terminal mode; **Log view** restores the normal log screen. The existing
  TX editor and its Ending setting are independent. The console menu's **Enter**
  selects CR (default), LF or CRLF; **Backspace** selects DEL (default) or BS.
  Only physical keypresses use these mappings: IME composition, modified control
  keys and pastes retain xterm's handling without an added suffix.
- Device shell support provides completion, history and remote prompt redraw.
  ON preserves the visible screen and continues at the current cursor; default raw RX
  preserves CR, Backspace and ANSI cursor/erase sequences. OFF restores the retained normal log view.
  Normal RX parsing, event detection and asynchronous file logging continue
  independently. Time/line navigation belongs to the retained normal log view.
  Incoming device logs may still disrupt the prompt; the app does not maintain
  a separate local editing line or reconstruct the device's command buffer.
- Ctrl+C copies selected text; without a selection it sends the interrupt byte.
  App search/navigation shortcuts remain available. Saved command shortcuts are
  suspended while typing directly in xterm.
- The rightmost fixed 24-pixel terminal icon opens the **Console input / Log view**
  choices, local echo, **Enter**, **Backspace** and **Receive newline** settings.
  Receive newline defaults to **Original**, preserving CR redraw and ANSI editing.
  Optional LF→CRLF, CR→CRLF and Auto (CR/LF) corrections affect only future console
  RX display. Existing CRLF pairs, including pairs split between RX batches, remain
  one newline; changing the correction does not rewrite existing screen history.
  Normal RX parsing, event detection and file logging retain their original data.
  Echo, Enter, Backspace and receive-newline choices are saved in the profile;
  enabling console input itself remains session-only.
  Local echo defaults on so typed text is visible without device echo; disable
  it when the device itself echoes input. Local display editing supports
  Backspace/Delete, Left/Right, Home/End, wide/combining characters and wrapping
  within the current viewport, without erasing the prompt or prior logs.
  Device responses and resize end ownership of that local display span;
  completion and history remain device-owned.
  Characters are still sent immediately; Enter supplies the selected execution newline
  to the device's line editor. The bounded display mirror never delays or
  rewrites TX. It retains at most 16,384 characters and 32 pending echo chunks;
  overflow or an uneditable span stops direct input with a visible error.
- Local echo edits only the display. Backspace/DEL, Tab and ANSI arrow bytes
  still go to the device; a line-only parser can reject them. Older serial-lab
  firmware rejects the entire line with `ERR LINE_TOO_LONG_OR_CONTROL max=511`.
  Updated firmware handles BS/DEL, Ctrl+C and command/fixed-argument Tab completion
  in LAB text mode. Send `CONSOLE ON` and disable app local echo for remote editing.
  Use the TX editor when editing commands for such a device; a fresh uppercase
  `STOP` plus Enter is accepted, while lowercase `stop` is not a command.
- Direct input turns off on disconnect, HEX mode, view pause or an unavailable terminal.
  Clear screen also returns to Log view, even when the screen only contains local
  echo. It sends no Enter or cancel key. The device may still have a partial command.
  GUI sequences keep ON and raw RX history; typing/paste is locked only while running.
  Accepted input drains before sequence TX. Finish/cancel an unfinished terminal command
  first so a sequence cannot append to it. It is unavailable during a bridge or automation
  reservation. Turn it off before starting an AI/CLI operation or a bridge.
- TX and direct input share the remote shell's current line. Finish or cancel a
  partially typed command before sending a command from the TX editor.
- Pending input is bounded to 32 chunks, each at most 16,384 UTF-16 code units.
  Oversize paste, queue overflow or a write failure stops direct input and
  reports a TX error; unsent input is canceled instead of replayed on reconnect.
- Direct RX display buffers up to 1 MiB and 1,024 loss markers. Hidden consoles
  parse full 32 KiB batches and show the remaining bytes on return. Overflow
  cancels unsent input immediately and reports a display error. Log view returns
  and normal RX logging continues. Check the device for any partially received
  command before turning console input on again.
- Direct TX records still reach asynchronous file logging and event detection.
  Successful keys are coalesced into bounded retained TX records on Enter/size limit/OFF,
  including unsubmitted text. Controls are escaped to preserve actual transmitted evidence.
  These records return on OFF without injecting per-key rows into the ON screen.
  They do not populate saved-command history.
- ON search counts and selects rendered xterm screen/scrollback contents using the same
  case/word/regex matcher as OFF. Results are manual snapshots; refresh after screen
  changes. Scrolling keeps surviving matches aligned. Refresh after inserting or
  deleting rows, switching buffers or resizing to locate matches again. A screen capture
  over 16 Mi characters reports an error instead of returning partial counts.

## Profiles

- Profile loading normalizes invalid or missing fields to safe defaults.
- Profiles using the former `MatchMode: Text/Hex` fields are migrated when read;
  newly saved profiles use `Mode: Terminal/Hex`.
- Older profiles should load gracefully, but newly added settings may use
  defaults until saved again.

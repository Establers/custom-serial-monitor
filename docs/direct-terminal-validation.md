# Direct terminal input and RX rendering

Direct input uses xterm keystrokes and configurable physical Enter/Backspace keys, and a separate,
generation-bound raw RX display buffer. The normal `LogPipeline` still receives
the same chunks and continues parsing, rule detection and asynchronous file
logging. Its escaped log text is not sent to the interactive screen.

Enabling direct input preserves visible logs and the cursor. Disabling it restores the
retained normal log snapshot. In the default Original mode, `CR`, `BS`, ANSI cursor/erase sequences and partial
prompts stay intact in the direct screen. Streaming decoding supports split
UTF-8 and CP949 characters. The device still owns completion and prompt redraw;
completion and history remain device-owned.

The rightmost fixed 24-pixel terminal icon opens a right-aligned **Console input / Log view** menu with
local echo and compact **Enter**, **Backspace**, **Receive newline** submenus showing current choices.
Defaults are CR, DEL and Original. Enter can send LF/CRLF and Backspace can send BS;
pastes, Ctrl/Alt combinations and IME composition keep xterm handling. RX correction
supports LF→CRLF, CR→CRLF and Auto without doubling CRLF across host batches.
Correction affects future console display only; byte logging, parsing, event detection
and retained normal logs are unchanged. All four preferences survive profile save/load,
while console input activation remains session-only.
Local echo defaults on for devices that do not echo keystrokes, and can be
turned off for shells with their own echo. Printed input appears immediately;
Enter sends the selected newline for the device to execute its accumulated command. Native
WebView2 focus is assigned before focusing/verifying xterm's textarea, after the
menu finishes closing.
The local display mirror is limited to 16,384 characters and 32 pending echo
chunks. It uses the bundled xterm Unicode widths and grapheme segmentation,
and redraws only its own span across wrapped rows. Empty/excess Backspace
cannot erase the prompt. Device RX and resize relinquish the local span;
out-of-viewport edits and display failures stop direct input with an error.
The mirror never buffers a command for TX or rewrites the bytes sent.
For example, typing `STOX`, Backspace, `P`, Enter displays `STOP` but sends
`53 54 4F 58 7F 50 0D`. Older lab firmware rejects that control-containing line;
plain `53 54 4F 50 0D` returns `OK STOP`. Updated lab firmware handles BS/DEL,
Ctrl+C and command Tab completion in LAB text mode. Use the TX editor for a
line-only device without terminal editing. A real shell must support terminal editing controls.

The raw RX observer copies the borrowed bytes once into a 1 MiB ring.
Small reads share the byte budget. A UI timer schedules decoding on a worker
in batches of up to 32 KiB and waits for xterm to acknowledge each write.
Hidden or minimized consoles process full 32 KiB batches. A shorter tail
waits for the next full batch or for the tab to become visible.
Hidden and minimized consoles suppress automatic xterm replies. Visible
console replies bypass the local keyboard echo queue.
A reported overrun ends the current decoder stream and cancels an unfinished
ANSI escape on the display. A buffer pressure warning preserves that stream.
The ring can hold up to 1,024 pending loss markers. Search drains the bytes
already queued when it acquires the display gate, including multiple batches.
New arrivals wait for the next display tick. Overflow immediately cancels the
paired input session, including unsent keys, even if the display gate is busy.
The UI reports one display error and returns to Log view. The TX error counter
is unchanged and normal RX logging continues. Old connection generations,
stopped sessions and stale browser session IDs cannot append to a new screen.
After 3 seconds without an acknowledgement the host checks the exact session
and request against the browser's last successful direct write. A late native
reply takes precedence. Normal log and restore writes retain their own timeouts.
Closing the console releases its host wait, including during search. The browser
rejects late messages and cancels queued direct writes before checking for idle.
A zero-length xterm write can confirm progress past a missing callback.
The target for handoff is 350 ms. A delayed dispatcher gets up to 100 ms
to deliver a pending script result, with a final check for a busy parser.
Only a failed handoff reloads the terminal page. Loading and redraw take
additional time. The port stays open and a replacement session retains its
own RX buffer. Input resumes when the replacement controls the display.
For MOCK, a canceled key is rejected before publication. Once observers
have received the echo, parser delivery lasts until admission or disconnect.

## Automated reproduction

`TerminalOutputBufferTests` sends the same RX chunks through the raw display
buffer and normal C# `LogPipeline`. It exports the actual decoded batches when
`SERIALMONITOR_TERMINAL_RX_FIXTURE` is set. The browser check consumes those
batches through the shipped `serialMonitorAppendDirectOutput` function, rather
than calling `terminal.write` with hand-written echo text.

```powershell
$env:SERIALMONITOR_TERMINAL_RX_FIXTURE = "$PWD/artifacts/direct-rx-fixture.json"
dotnet test SerialMonitor.WinUI.Tests/SerialMonitor.WinUI.Tests.csproj -p:Platform=x64 --filter 'FullyQualifiedName~TerminalInputSessionTests|FullyQualifiedName~TerminalOutputBufferTests|FullyQualifiedName~TerminalConsoleProfileTests'
# NODE_PATH may point to an existing Playwright installation.
node --test scripts/test_console_input.mjs
node scripts/test_xterm_console_settings.cjs
node scripts/test_xterm_direct_input.cjs
node scripts/test_xterm_direct_rx.cjs
node scripts/test_xterm_local_echo.cjs
node scripts/test_xterm_command_shortcuts.cjs
```

Coverage includes device Backspace deletion, split ANSI cursor moves, CR/erase
history redraw, a prompt restored after an asynchronous log, LF without CR,
split multibyte decoding, stop/reconnect fences, bounded input/output queues,
and unchanged escaped normal-log snapshots after direct input ends.
Browser input checks also cover preserving existing logs on enable, printable
input/Backspace/Enter without remote echo, turning local echo off, and restoring
textarea focus after an unrelated menu/button has focus.
Local display regressions include prompt boundaries, excess deletion, middle
insertion, wide glyphs, split combining input, wrapped deletion/navigation and
Ctrl+C at a full final row.
ZWJ and flag graphemes split across the right edge are checked against independent
xterm writes for cursor movement, insertion and deletion, keeping grapheme editing
separate from code-point wrapping.

The native tab smoke test (`scripts/test_tabs_native.ps1 -AppPath <exe> -StabilityChecks`)
checks hidden console delivery and input blocking during a display stall using MOCK.
Run `-ConsoleChecks` separately for rapid OFF/ON, stale input, and intentional
3.65-second and 650-ms UI pauses while the renderer is healthy.
Physical device editing and long-running UART stability require separate checks.

## Retained TX, rendered-screen search and sequences

Direct TX still sends each key immediately and feeds the original file/event/
protocol evidence once. A bounded 4,096-character accumulator separately coalesces
successful writes into retained TX rows on Enter, Ctrl+C, size limit or session
end. OFF flushes even an unsubmitted fragment after the worker stops. Control
bytes are escaped (`\b`, `\x7F`, `\t`, `\x1B`); these rows describe actual
sent keys rather than guessing the remote shell's completed command. No TX rows
are injected into the live cursor-owned screen. Unsent queued input is excluded.

ON search captures the active xterm screen and scrollback after pending render
writes. Wrapped rows form logical lines; ANSI redraw/erase, local echo, tab cells,
wide/combining characters and alternate-screen contents are read from rendered
cells. The existing host search engine supplies counts, result pages, case/word/
regex semantics and offsets. Each snapshot tracks the number of trimmed rows
with one scrollback listener. Selection checks the session, snapshot, surviving
row and rendered text. Inserting or deleting rows, changing buffers or resizing
invalidates the mapping. An empty or zero-hit search releases the mapping.
The browser regression fills 50,000 rows with duplicate text and checks both
sides of the eviction boundary without registering per-line markers.
Results remain manual snapshots, marked stale
when the screen changes; Search/Enter/Refresh captures again. ON/OFF resets the
search snapshot so counts from different views are never mixed. Capture is bounded
to 16 Mi characters; an oversize snapshot reports an error instead of truncating.

A GUI sequence keeps the same direct session, raw RX screen and scrollback. While
running (including paused/delay/RX-check phases), native and browser input gates
reject typing and paste. Previously accepted writes drain through the ordered
queue before sequence TX; keyboard input resumes in the same session on completion,
stop or error. A partially entered command must first be finished with Enter or
canceled with Ctrl+C; the app never silently executes or deletes it. Disconnect,
HEX mode, view pause and bridge/automation reservations retain their prior OFF rules.

Validation: `TerminalTransmitHistoryTests`, `TerminalSearchContentTests` and
`scripts/test_xterm_direct_search.cjs`. Set
`SERIALMONITOR_TERMINAL_SEARCH_FIXTURE` to a JSON path; run the browser script,
run `dotnet test` with the same variable, then rerun the browser script. It exports
actual screen snapshots, runs the real C# matcher, then replays every resulting
highlight request in the shipped terminal. No native GUI or physical UART is used.

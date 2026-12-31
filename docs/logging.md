# Logging Behavior

Each serial tab has its own asynchronous plain-text log, queue and file writer.
Switching tabs leaves recording running. Closing a tab drains its queue while
other tabs continue recording. Event detection is independent from file logging.

## Log Save ON/OFF

- Every app start and profile load resets Log Save to OFF. The value is never
  restored from a saved profile; the user must explicitly press LOG ON.
- Turning Log Save ON while connected starts the background file writer before
  new lines are accepted for disk logging.
- Turning it ON while disconnected arms logging for the next connection.
  An exact file name reserves the full path within this window. Other tabs must
  choose another name or folder for recording or export. Canceling the pending
  capture releases the reservation. No empty file is created while waiting.
  A different process can still create the file before connection. In that case
  recording fails and the existing file is preserved.
- Turning Log Save OFF immediately stops new file-log enqueues, drains lines
  already accepted by the bounded writer queue, flushes, closes the file, and
  retains the completed file path for Open and Copy path actions.
- The file writer bounds the queue to 100,000 records and 64 MiB. Admission
  charges the larger of the encoded line size and the conservative source size
  estimate. The queue keeps the timestamp, direction, file text and accounting
  data. Raw RX arrays and separate display previews can be released independently.
  The writer flushes at 100 records, 1 MiB or two seconds, including during idle RX.
- `Accepted`, `Durable`, `Uncertain`, and `Abandoned` counts are tracked
  separately. A write/flush failure retries the current uncommitted batch in a
  new segment up to three times; a successful retry can duplicate data because
  the completion state of the failed write is unknowable.
- Directory checks, file open, write, flush, and close each have a 30-second
  timeout. After a timeout, the writer reports a fault and cancels the operation
  in the background. The stream stays reserved until both the operation and
  its cancellation callbacks finish. Late opens and cleanup share a limit of
  four outstanding operations. Naming changes and size rotations use the same
  flush-and-recover path as periodic flushes.
- `Durable` means the writer's flush completed and the data reached the
  operating-system file stream. It does not promise survival of power loss or
  kernel failure; WAL/fsync-on-every-batch is intentionally not part of this
  plain-text logger.
- RX, TX, MARK, and system lines use the same ordered serial log stream.
- Terminal rendering and event detection continue while Log Save is OFF.

## Export Logs

- Use the **Export logs** icon (up arrow) immediately to the right of
  the record/stop icon in the connection toolbar to save records
  received before Log Save was enabled. The same action remains available in
  the Log tab's Actions row and the LOG button's right-click menu.
- Pressing Export logs immediately snapshots all records still retained in memory,
  including records hidden by view filters, before opening the save dialog. Records
  arriving while choosing the name/folder are excluded. The snapshot does not change
  when live reception, Clear, or retention rollover subsequently changes the view.
- The suggested name starts with the optional tab name and the last connected
  port, even if the next port has already been selected. The rest of the name
  uses `yyyy-MM-dd_HHmmss.fff_to_yyyy-MM-dd_HHmmss.fff_logs.log` for the first
  retained record's local timestamp and the button-click time.
  Both dates are included for captures spanning midnight. The first time is the
  start of retained history, which can differ from the session start after Clear
  or retention rollover. Editing the filename does not change the captured range.
- The UTF-8 `.log` / `.txt` file uses the live file logger's timestamp, RX/TX/MARK/SYS
  prefixes and original per-record Terminal/HEX representation. It is independent
  of the current timestamp visibility, filters, and highlight colors.
- Formatting and streaming writes run in the background. Reception and live file
  logging continue; this action does not enable Log Save for future records.
  A non-modal progress panel shows the percentage and written/total record count;
  other controls and terminal rendering remain available. Progress is sampled every
  100 ms using one pending value rather than queuing a UI callback per record.
  Preparation is indeterminate, and the percentage stays below 100 until the final
  flush, close and file replacement finish. Cancel stops the current export; another
  export can be started after cleanup. A completed replacement is reported as saved
  even if Cancel arrives immediately afterward.
  The panel sits at the upper right of the log viewport, leaving TX controls and
  inspector settings available. The destination picker only selects a path; it
  does not create an empty destination before export, so cancellation does not
  leave an empty reserved file behind.
  An active live log file cannot be overwritten. Concurrent exports from tabs to
  the same path are rejected. A new file created at that path during export is
  preserved and the export fails. Other selected files are replaced
  only after a successful write; a failed or canceled export removes its temporary
  file and preserves the previous destination. Closing the app cancels the export.
- Only retained records can be saved. Records removed by the configured retention
  limit or Clear, lost to UI overload, or omitted during Pause View are unavailable.
  For complete long-running capture, enable Log Save before receiving data.
- Export and live logging share CPU, memory, and storage bandwidth. A large
  export can compete with live writes on slow storage, and its snapshot keeps
  original records alive while the save dialog is open and until export completes
  or is canceled. See [the concurrent export review](log-history-export-review.md)
  for measurements and remaining limits.
- The measured ~3.3ms snapshot time covers reference copying, not file writing.
  Long payloads are streamed without constructing one whole-file string, but
  completion time and disk usage depend on total encoded bytes. A million
  records averaging 1KB of UTF-8 payload need roughly 1GB; averaging 10KB needs
  roughly 10GB, plus timestamps and direction prefixes. Retention is bounded by
  record count, not total payload bytes. Long records can therefore still use
  substantial memory. The non-modal progress panel and Cancel remain useful.

See [the GUI and wording validation](log-export-ux-validation.md) for actual MOCK
reception, concurrent file logging, progress/cancellation, and screenshot evidence.

## Analyze saved serial logs

In **Log → Analyze saved logs…**, select one or more saved serial files. Confirm
the order and the directions recorded as HEX. Select Modbus RTU or BACnet MS/TP
when byte data is available. The read-only tab does not open a port, transmit,
run sequences, send notifications, or modify the source tab's rules.

The file stays on disk. Scroll through the entire log, filtered matches, search
results and packets. Drag the scrollbar to jump across the indexed range or
use Home and End to reach the first and last entries. Only the visible rows
and a small surrounding buffer are loaded. Select an event or packet to see
its original row. Use **Rules → Reanalyze** after editing the local copy.
See [the analysis guide and format limits](log-reanalysis.md).

## Live display during bursts

While data is arriving, the serial log spreads short bursts across screen
updates in arrival order. Each pass checks elapsed time after formatting each
record. At 3 ms, 400 records, or roughly 32 Ki characters, the remaining
records wait in the same bounded queue. The time budget is a soft limit.
One expensive record and the final screen update can take longer.

For a visible tab, the log consumer can also request one low-priority update
when its current RX input runs out. This applies to 1–40 queued records with
no deferred work and at least 10 ms since the previous drain. A paused or
hidden view, high load, or a larger backlog keeps the existing timer path.
Both paths use the same bounded queue, ordering and formatting budget.
See the [single-tab measurements](serial-live-cadence.md) for results.

Hidden tabs combine bursts and keep the same searchable history. Once a full
redraw is pending, the tab stops building redundant display messages until it
is visible again. Large log messages use a read-only WebView2 shared buffer
when available. The terminal parses large records in pieces and acknowledges
the complete message before accepting the next host write.

These limits affect the display queue only. Packet boundaries, event detection
and file logging are unchanged. If the bounded queue overflows, check
`Drop UI` for display losses. Use Log Save for a continuous capture.
See the [live display comparison](live-log-performance.md) for measured
trade-offs and reproducible checks.

## Diagnosing a pause

Right-click the status bar and choose **Copy status**. The last lines report
window-wide UI queue delays, the current load adjustment, and the tab's delayed
WebView2 frame requests. A frame wait measures the time from scheduling a live
write to its animation callback. It excludes idle time between packets.

The latest slow UI probe for each launch is saved asynchronously in
`%LOCALAPPDATA%\SerialMonitor\diagnostics\instance-*\last_ui_delay.txt`.
It contains timing and load counters only. A late background timer is recorded
separately from an unresponsive UI. See the [stability checks](serial-runtime-stability.md)
for thresholds, limitations and the minimize/restore regression test. The
[burst and GC review](serial-burst-review.md) covers live rendering and
outstanding writes when a tab becomes hidden.

The most recent instrumented UI callback taking at least 100ms also writes
`last_ui_work.txt` in the same instance directory. This captures the caller
when the work returns. The optional [UI stack observer](serial-ui-stalls.md)
can capture a managed stack during a pending delay. It takes a brief process
snapshot and is intended for separate diagnostic runs.

## Searching and copying during reception

Search and range copy capture the current visible history, including the
unfinished last line. New RX can continue while a worker searches the captured
rows or prepares text for Copy all visible, Copy since last TX or Copy since
last MARK. TX and MARK boundaries use the record direction. A device echo
containing `MARK >` cannot start a new range. Switching tabs or closing the
window cancels pending clipboard work.

Large Terminal and HEX selections are read in slices. Ctrl+C uses the selection
at the key press. The selection commands on the context menu use the selection
at menu opening. Copy completion can take longer while scrolling and other
input stay responsive. See the [interaction comparison](terminal-interaction-performance.md).

## Pause View

- Pause View freezes the current terminal snapshot. Records received during the
  pause are not retained in a visual backlog and are not replayed after Resume
  Live; new display output starts with records received after resume.
- The button briefly shows `Pausing View` while display work accepted before the
  click is drained through xterm. Once it shows `Resume Live`, no in-flight
  append from before the boundary remains and the terminal must not move.
- Serial RX, parsing, and event detection continue while the view is paused.
- `Keep saving file log` defaults to ON. When enabled, file logging continues
  independently of the paused view. When disabled, pause-period records are
  intentionally omitted from the file and a resume boundary records the gap.
- Pause omissions are counted separately as `PS` and summarized by the gray
  system boundary shown at Resume Live. `Drop UI` counts only actual UI-overload
  losses. Neither counter applies backpressure to RX, parsing, file logging, or
  event detection.
- A filter/format change, full re-render, minimize/restore, or xterm recovery
  cannot bring pause-period records back because they never enter the retained
  visual buffer.

## File Names And Rotation

- Leave the file name blank to use the tab name, port and local start time.
  A tab called `Sensor` on COM3 creates `Sensor_COM3_2026-12-17_143000_serial.log`.
  An unnamed tab or a tab named `COM3` on that port creates
  `COM3_2026-12-17_143000_serial.log`. Renaming a tab leaves an active file
  and its rotation segments under the original prefix.
- With a Log file name: the entered name is used exactly. No date, time,
  `_serial`, or extension is added.
- Every LOG ON creates a new file instead of appending. An explicitly named file
  must not already exist; LOG ON fails and preserves the existing file if it does.
- Automatic names use `_dup001`, `_dup002`, and so on for same-second collisions.
  Size rotation and recovery keep the suffix of the initial file. For example,
  `…_serial_dup001.log` continues in `…_serial_dup001_001.log` even if this tab
  rotates before the tab that created `…_serial.log`.
  Date changes do not split an active log file.
- Optional size rotation keeps the exact name for the first file and adds `_001`,
  `_002`, and so on before its extension for subsequent files. If a rotated
  segment name already exists, `_dup001`, `_dup002`, and so on are added instead
  of stopping file logging. A missing or invalid size threshold defaults to
  10 MB. The Log tab accepts this threshold as a whole number in MB; for example,
  entering `10` rotates at 10 MB.

## Log File Name

The Log tab's file name field is editable only while LOG is OFF. The current
configured value is shown beside it. Invalid Windows file names are rejected
instead of being silently changed. Leave the field empty to use the automatic
timestamp name.

## Terminal And HEX Content

Terminal RX lines use the host receive time of the chunk that completes the line.
A partial line keeps the last contributing chunk's receive time across idle flushes
and shutdown. With CRLF framing, a trailing CR waits for the next byte. If the
stream ends, changes mode, or has a gap before LF arrives, the CR is kept as data.

Each log line stores the display representation active when that line was
created. Terminal lines are written as decoded text. HEX lines are written as
byte-exact hexadecimal text. Switching modes does not rewrite earlier disk log
entries.

Bridge HEX logs keep a short on-screen preview but save the full byte sequence
to live files and history exports. Bridge Terminal decoding preserves partial
UTF-8/CP949 characters across idle, 50 ms latency and 64 KiB display groups.
Terminal and HEX bridge logs have a 50 ms grouping deadline, so continuous
external input does not have to stop before logs are emitted. UI scheduling and
queued rendering can add delay; this is not a serial packet boundary.
Stopping the bridge flushes accepted log data and delivers it to file/event queues before cleanup;
an incomplete trailing character uses the normal replacement policy at that
stream end. Bounded-queue saturation is still counted and can drop bridge logs.

## Events And Raw Binary

Detected events and before/matched/after context remain in bounded in-memory UI
buffers and can be copied from the Context tab. No `*_events.log` file or event
writer queue exists. Separate raw-binary `.bin` logging is not implemented or
shown as a setting.

# Multiple-instance isolation

Every live serial tab owns a separate connection, terminal, automation endpoint and recording pipeline. A window shares the WebView2 environment, display preferences, profile service, control permissions and reusable definitions. Separate launches use different WebView2 environments and diagnostics paths.

TX and search recall are saved by tab ID. Two windows restoring the same ID merge their history changes with the existing profile lease. The last save determines the list and order of open tabs. See [serial tabs](serial-tabs.md) for the user workflow and [input history](input-history-validation.md) for migration details.

## Audit

| Component | Ownership / external sharing |
| --- | --- |
| Serial RX/TX, reconnect, bridge | Per-tab services, channels, workers and cancellation sources. COM handles belong to the owning tab. |
| Parsing and Terminal/HEX mode | Per-tab pipeline, decoder and line parser. |
| Event detection and sequences | Per-tab detector, runner, channels, counters and cancellation. |
| Log history, filter/search, selection, scroll, pause | Per-tab view models, queues and xterm document. |
| WebView2 browser/profile/cache/storage | Unique launch directory and ExclusiveUserDataFolderAccess. Never falls back to a shared environment. |
| Runtime errors and health | Unique launch directory; another launch cannot overwrite or clear the files read by health. |
| Serial file capture | Independent writer and queue. Automatic names use atomic CreateNew and collision suffixes. Explicit existing names are rejected. |
| Tray notifications | Identified by each window's HWND plus its icon ID. |
| Default profiles / update preferences | Shared persistent values; update preference writes use an OS file lock and merge changes. |
| TX/search recall histories and last search text | Persisted per tab ID. Profile saves merge local changes with disk while holding the profile file lease. |
| Clipboard / Windows theme / hardware / CPU / disk | OS resources. Clipboard changes are global; System theme follows Windows; one COM port cannot be independently owned by two launches. |

## Automated checks

After building the Release solution, run the WinUI checks from the build workspace root.
Each run uses a temporary profile. The first uses MOCK for concurrent recording and
tab switching. The second exercises reset, shared edits, reopen and a simulated
failure during shutdown while a sequence deletion is pending.

```powershell
$app = 'SerialMonitor.WinUI/bin/x64/Release/net11.0-windows10.0.19041.0/win10-x64/SerialMonitor.WinUI.exe'
./scripts/test_tabs_native.ps1 -AppPath $app
./scripts/test_tabs_native.ps1 -AppPath $app -ProfileChecks
./scripts/test_tabs_native.ps1 -AppPath $app -GroupChecks
./scripts/test_tabs_native.ps1 -AppPath $app -FocusChecks
```

The group check starts and stops recording from a neighboring pane and verifies
the saved MOCK data. The focus check exercises pointer and keyboard focus
requests on visible controls without invoking their commands. It also checks
programmatic focus, superseded requests, disconnected SSH tabs and notifications
arriving after a panel unload or tab close. It holds an xterm redraw across
tab closure and minimizes and restores the test window before and after closing
the Protocol page. The live tab must respond each time. The released page and
its timers must stay idle.

Keep window subscriptions on the tab host. A closed page can still receive
native window changes after removing its handler. Forward events only to
current pages and recheck the page lifetime when pending terminal work resumes.

The focus check also injects a batch failure into its disposable process.
The synchronous UI batch, status and Protocol timer callbacks record the
managed exception, source and HRESULT in each instance's last_runtime_error.txt
before rethrowing. The diagnostic write uses the bounded fatal-exit flush.

Keep `GettingFocus` observational. Collapsing the old group's tools during that
event can terminate the process. Record the requested input mode there and
activate the target group only after focus lands on the intended control.

For service and browser isolation checks, run these commands.

```powershell
dotnet test SerialMonitor.WinUI/SerialMonitor.WinUI.sln -c Debug -p:Platform=x64
node scripts/test_xterm_theme_isolation.cjs
node scripts/test_xterm_instance_isolation.cjs
```

The browser scripts require Playwright and Edge; NODE_PATH can point at the bundled
runtime packages. They use disposable browser profiles and do not use the user's
browser. The theme test deliberately shares one browser context to verify the
per-page theme remains independent even when browser preferences change. The
instance test launches separate Edge processes/profiles and checks retained
history, clear, selection, scroll, font, capacity, theme, reload, browser storage,
and continued appends after the other browser exits.

RuntimeComponentIsolationTests exercises concurrent service instances: MOCK TX
and reconnect, visible buffer changes, stopping event detection, independent
sequence cancellation, and simultaneous disk captures. RuntimeInstanceStorageTests
checks distinct cache/diagnostic paths, protection of active caches during another
startup/shutdown, abandoned-cache cleanup, preservation of profiles/diagnostics,
and cancellation. Real Windows file/directory locks also verify that failed cache
deletion preserves the owner marker and succeeds on retry after the lock releases.

InputHistoryIsolationTests covers both shutdown orders, three concurrent port
writers, writers using the same port, stale saves after clears, canonical COM
names, MOCK/no-port separation, pending reconnect selections, retention limits,
and production view-model TX/search Up/Down navigation after switching ports. It
also verifies legacy common/slot import, preservation of the exact original JSON,
migration idempotence and refusal to overwrite when the backup fails.

A local native WebView2 smoke fixture also created two real controllers with the
same unique-directory/exclusive-access policy. Their browser process IDs differed;
after the first BrowserProcessExited event, the second controller retained its
light theme and old log and accepted new data. The fixture used a hidden native
parent and timer-driven frame callbacks to exercise appends without opening UI.
Its source is saved locally under artifacts/webview-isolation (generated, ignored).

These browser fixtures exercise the shipped xterm assets. They are not a complete
UI test of two WinUI windows or a test using two physical serial devices. Use the
multi-instance steps in manual_test_checklist.md for that final hardware/UI check.

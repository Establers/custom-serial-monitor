# Serial Monitor plugin

Install `serial-monitor@serial-monitor-tools` on the machine running the agent.
The plugin uses the CLI by default and includes both skills. It starts no MCP server.

- **Windows** needs no Python. Use `serial-monitor-control` with the running Windows
  app and `scripts/Invoke-SerialCtl.ps1`. The wrapper honors the CLI pin and
  read-only policy. An older CLI without read-only support fails closed when restricted.
- **Linux, WSL and Remote-SSH** use `serial-monitor-ssh`. The updated Windows
  app prepares a private CPython 3.15.3 on first share if Linux lacks Python.
  For this feature, download the refreshed v1.10.0 app. Its CLI advertises `read-only-cli`.
  An explicitly connected SSH MCP owns its share. Never launch a second client.

For a running CLI, choose **Plugin permissions** at the terminal shield. Local access applies across tabs until changed. Linux requires separate sharing for the chosen tab and account.
Check for `local-terminal-control` in `describe` and follow the [terminal workflow](skills/serial-monitor-control/references/terminal.md).

For remote Linux agents, share a serial tab over SSH and follow the bundled
`serial-monitor-ssh` skill. Full tab control requires separate permission.
Check the [support matrix](https://github.com/Establers/custom-serial-monitor/blob/main/docs/automation-compatibility.md).

Check for `quick-commands` and `event-stats` on both endpoints. Preview and
manage saved commands with [quick commands](skills/serial-monitor-control/references/cli.md#quick-commands).
Use [event statistics](skills/serial-monitor-control/references/cli.md#event-statistics)
to inspect counts and intervals without sending or resetting anything.

With `log-rules` in both the CLI and GUI, use `serial_rule_list` and
`serial_rule_apply` to preview and save Terminal and HEX rule batches.
See the [CLI examples](skills/serial-monitor-control/references/cli.md#terminal-and-hex-log-rules).

Plugin 1.1.2 covers targeting individual serial tabs and protecting shared sequences.
Check the GUI and CLI for `serial-tabs` and `sequence-inheritance-guard` support.
Use the tab's `instanceId` even when two tabs have the same label. Recheck it on reopen.

Plugin 1.1.1 and later support launcher diagnostics with `-Mode doctor`, a per-user CLI pin and
`-ReadOnly`. Use `serial_doctor` in MCP to compare GUI and CLI capabilities. Newer builds
provide Modbus RTU, scoped capture cancellation, live pages, RX checks and JSON reports.
See [installation](skills/serial-monitor-control/references/installation.md).

Plugin 1.5.0 uses one private Markdown note per firmware root. The
[Windows skill](skills/serial-monitor-control/references/firmware-notes.md)
uses `%USERPROFILE%\.serial-monitor\skills\docs\`. **Plugin → Open project notes**
in the updated Windows app opens this folder, creating only the directory if missing.
The [Linux and Remote-SSH skill](skills/serial-monitor-ssh/references/firmware-notes.md)
uses `~/.serial-monitor/skills/docs/` on the agent host. Notes stay on that host.
The default for new notes is English. Keep the language of existing notes unless
the user requests a change. Preserve literal commands and RX, and reply in the user's language.

The skills use the absolute project path to distinguish checkouts. Keep build and
flash instructions, model codes and aliases, protocol details, reusable test packets
and actual RX evidence together. Read-only lookups create nothing. Old shared and
checkout notes stay in place without automatic lookup, import or deletion.

Earlier updates include validation, cancellation under load, serial session binding,
capture paging and multibyte sequence expectation guidance. Automation with `sequence-rx-check`
accepts lowercase `kind: "rxCheck"` steps. GUI import uses its separate format.
Application 1.6.2 or later is recommended for the corresponding runtime fixes.
Update both the program and plugin, then reconnect MCP in a new host session.

Plugin identity: `serial-monitor@serial-monitor-tools`.
Git marketplace: `Establers/custom-serial-monitor`.

The launcher discovers `tools/serialctl.exe` beside a bundled local marketplace,
from a uniquely located running GUI (including portable apps whose plugins were
cached elsewhere), through installer registration, or at the default per-user
install location. Several running GUI instances from one folder share one CLI;
different folders require explicit selection. `SERIAL_MONITOR_CLI` selects another
installation when the AI host passes that variable to its stdio MCP process.
Restart the AI host after changing its environment. Hosts that filter MCP
environment variables, including Codex CLI 0.164.0-alpha.11.1, need automatic
application discovery or manual MCP registration with an absolute executable path;
setting the variable in the parent shell alone is insufficient.
The launcher performs a bounded, read-only `serialctl describe --json` compatibility
check before starting MCP. It never opens a port, starts the GUI or sends device
commands during discovery.

Optional Windows MCP uses `scripts/Start-SerialMonitorMcp.ps1` and the
`mcp.windows.json` example. Register it explicitly with a stable absolute path.
Keep the same read-only policy. Existing manual registrations are not modified.

The canonical skills live under `skills/` in the source repository. Run
`scripts/package_agent_plugin.ps1 -SyncOnly` after editing them and commit the
generated copies of both skills. CI checks that the copies are in sync.

See the [plugin guide](https://github.com/Establers/custom-serial-monitor/blob/main/docs/agent_plugins.md)
for installation, updates, migration from standalone skills/MCP, and troubleshooting.

# Serial Monitor plugin

Install `serial-monitor@serial-monitor-tools` on the machine running the agent.
The launcher uses `python3` on PATH to detect Windows or Linux. It needs only
the standard library. Both skills are included.

- **Windows** starts the PowerShell MCP launcher. Use `serial-monitor-control`
  with the running Windows app (1.6.0 or later).
- **Linux, WSL and Remote-SSH** use `serial-monitor-ssh`. The plugin provides
  the SSH guide as a resource. Device tools come from the shared Linux CLI
  or an explicitly connected SSH MCP. Startup leaves both shares available.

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

Plugin 1.0.3 added shared Markdown product memory at
`%LOCALAPPDATA%\SerialMonitor\Notes`. The skill directs the agent to read relevant
notes before device work and maintain protocol/test knowledge with ordinary file
tools. The GUI Plugin tab's **Open memory** button creates missing starter files
and opens the folder. Existing notes and customized templates are preserved.
Products are identified by model/code, aliases and distinguishing details;
similar names alone never justify merging entries.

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

The root portable manifest and `mcp.json` serve Codex and Copilot; the
`.claude-plugin` manifest and `.mcp.json` serve Claude Code. No install hook changes
global instructions, permissions, environment variables or client configuration.
The marketplace root supplies the native `.agents/plugins/marketplace.json` for
Codex alongside `.claude-plugin/marketplace.json` for Claude Code and Copilot.

`mcp.codex.json` is only for the legacy Codex manifest fallback. Its 90-second
timeout does not configure modern portable-plugin clients. Keep collection windows
within the active AI host's timeout, or change that host's supported timeout setting.

The canonical skills live under `skills/` in the source repository. Run
`scripts/package_agent_plugin.ps1 -SyncOnly` after editing them and commit the
generated copies of both skills. CI checks that the copies are in sync.

See the [plugin guide](https://github.com/Establers/custom-serial-monitor/blob/main/docs/agent_plugins.md)
for installation, updates, migration from standalone skills/MCP, and troubleshooting.

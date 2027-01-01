<div align="center">
  <h1>Serial Monitor</h1>
  <p>Watch UART output while you build firmware locally or reboot a board over SSH.</p>
  <p>
    <a href="https://github.com/Establers/custom-serial-monitor/releases/latest"><img src="https://img.shields.io/github/v/release/Establers/custom-serial-monitor?display_name=tag&amp;style=flat-square" alt="Latest release" /></a>
    <a href="https://github.com/Establers/custom-serial-monitor/actions/workflows/ci.yml"><img src="https://github.com/Establers/custom-serial-monitor/actions/workflows/ci.yml/badge.svg?branch=main" alt="Build and test status" /></a>
  </p>
  <p>
    <strong><a href="https://github.com/Establers/custom-serial-monitor/releases/latest/download/SerialMonitorSetup.exe">Download installer</a></strong> ·
    <strong><a href="https://github.com/Establers/custom-serial-monitor/releases/latest/download/SerialMonitorPortable.zip">Portable ZIP</a></strong> ·
    <a href="#ai-plugin-install">AI plugins &amp; skills</a> ·
    <a href="#cli-and-mcp">CLI &amp; MCP</a> ·
    <a href="https://github.com/Establers/custom-serial-monitor/releases/latest">Release notes</a> ·
    <a href="README.ko.md">한국어</a>
  </p>
</div>

## Quick start

Requires **Windows 10 or 11 (x64)** and Microsoft Edge WebView2 Runtime.
The binaries are unsigned. Verify the [SHA-256 checksum](https://github.com/Establers/custom-serial-monitor/releases/latest), then run the installer or extract the entire ZIP and launch `SerialMonitor.WinUI.exe`.

1. Select a COM port, match the device’s baud rate and choose **Terminal** or **HEX**.
2. To capture the first boot message, choose a folder under **Log** and select **Start Logging** before connecting.
3. Click **Connect** to see received (RX) and sent (TX) data. Press `Ctrl+T` to open another tab and drag it to an edge to split the view.

## Features

| Task | What you can do |
| --- | --- |
| [Serial consoles](docs/serial-tabs.md) | Watch multiple COM ports in up to four panes. Type directly into a device shell and reconnect automatically. |
| [Serial diagnostics](docs/serial-control-lines.md) | Control DTR and RTS, check [RX bus utilization](docs/bus_utilization.md) or inspect another app’s traffic through a [COM bridge](docs/bridge-log-verification.md). |
| [Local terminals](docs/serial-tabs.md#터미널) | Open PowerShell, Command Prompt, Git Bash or WSL in your project folder. Set a default shell. |
| [SSH and SFTP](docs/ssh-sftp.md) | Record shell output, reuse commands, transfer folders, change permissions and edit remote files in Monaco. |
| [Live logs](docs/logging.md) | Rotate log files by size, export retained history and check **Health** for overloads or write errors. |
| [Saved logs](docs/log-reanalysis.md) | Choose **Analyze saved logs…** under **Log** to search split files in a read-only tab. Jump to a timestamp with `Ctrl+G`. |
| [HEX inspection](docs/hex_selection_inspection_plan.md) | Select 1–8 bytes to compare byte orders. Hold `Shift` for binary, ASCII and floating-point values. Select across entries to measure elapsed time. |
| [Search and alerts](docs/rules-sharing-and-regex.md) | Find matches with `Ctrl+F`, filter traffic and highlight text, regex or HEX patterns. Track event counts and intervals by port. |
| [Commands and sequences](docs/sequence_authoring.md) | Fill in variables like `{RPM}` in a saved command and preview the result. Repeat TX steps, verify replies with **RX Check** and reuse profiles. |

## Protocols

- **[Modbus RTU monitoring](docs/modbus-rtu-analysis.md)** — Match requests to replies, check CRCs and timing, and track register and bit changes.
- **[Modbus RTU testing](docs/modbus-rtu-monitor.md)** — Read a group once, poll multiple groups or write values. Export device definitions, read groups, commands and settings to one JSON file with **Share setup**.
- **[Modbus RTU simulation](docs/modbus-roles-and-sensor-simulator.md)** — Test how a master handles delays, missing replies, CRC errors and exceptions.
- **BACnet MS/TP** — Inspect packets in live traffic or saved HEX logs.

<a id="ai-skill-install"></a>
<a id="ai-plugin-install"></a>

## AI plugin and skills

Install **`serial-monitor`** where the agent runs. Windows PowerShell and Linux shells use the same Git commands. The plugin uses the CLI by default. **Windows needs no Python.** MCP is optional.

On the first SSH share, the Windows app reuses Python 3 on Linux or [downloads a private copy](docs/ssh-serial-agent.md#python-자동-준비) for that account.

**Already on v1.10.0?** If the Plugin tab still shows **Open memory**, download the [refreshed installer or portable ZIP](https://github.com/Establers/custom-serial-monitor/releases/tag/v1.10.0) for **Open project notes** and plugin v1.5.0. The app version stays the same. Update Git-installed plugins separately.

**Install for Codex**

```sh
codex plugin marketplace add https://github.com/Establers/custom-serial-monitor.git
codex plugin add serial-monitor@serial-monitor-tools
```

**Update an existing Git installation**

```sh
codex plugin marketplace upgrade serial-monitor-tools
codex plugin list
```

Restart Codex Desktop or start a new CLI session. Both skills are included.

| Agent host | Active workflow |
| --- | --- |
| Windows | [`serial-monitor-control`](skills/serial-monitor-control/SKILL.md) runs `serialctl.exe` through PowerShell. Run Serial Monitor under the same Windows account. |
| Linux, WSL or Remote-SSH | [`serial-monitor-ssh`](skills/serial-monitor-ssh/SKILL.md) uses the shared CLI or an explicitly connected SSH MCP server. Enable [Share serial over SSH](docs/ssh-serial-agent.md) in the Windows app. |

Plugin v1.5.0 keeps build and flash instructions, protocol details and test results in
[one private note per firmware project](docs/agent_plugins.md#프로젝트별-전용-노트).
New notes default to English. Existing notes keep their language, and the agent replies in yours.
**Plugin → Windows quick start → Open project notes** opens `%USERPROFILE%\.serial-monitor\skills\docs\` in the updated app.
Linux and Remote-SSH agents use `~/.serial-monitor/skills/docs/` on their own host.
Read-only checks create no files. Earlier notes stay in place without automatic import or deletion.

<details>
<summary>Switch from the old Linux plugin (once)</summary>

Run these commands on the Linux host if `codex plugin list` shows `serial-monitor-linux` under installed plugins.

```sh
codex plugin remove serial-monitor-linux@serial-monitor-tools
codex plugin marketplace upgrade serial-monitor-tools
codex plugin add serial-monitor@serial-monitor-tools
```

</details>

The default SSH share allows status and saved capture queries. [Terminal access](skills/serial-monitor-control/references/terminal.md) is separate and off by default. Try this first.

> Show the connection status and summarize the latest saved RX capture. Don’t send anything to the board.

[Claude Code and GitHub Copilot](docs/agent_plugins.md) · [Standalone Windows skill](docs/agent_skills.md)

## CLI and MCP

The Windows app owns the COM port. Scripts and AI clients can capture RX, run sequences and verify replies through the same tab. Open the app and run these checks from its folder in PowerShell. They send no data to the device.

```powershell
.\tools\serialctl.exe describe --json
.\tools\serialctl.exe instances
.\tools\serialctl.exe doctor
```

With multiple tabs, pass `--instance <instanceId>` to `doctor` using the ID from `instances`. Check `compatible` and `warnings` before sending.

Use `serialctl.exe --read-only status` for inspection. For optional MCP, [register the server](docs/agent_plugins.md#선택-사항-mcp) with your client. Check `tools/list` for the tools available in that session.

[CLI and MCP guide](docs/ai_control.md) · [Commands and permissions](docs/automation-compatibility.md) · [Verification](docs/ai_control.md#검증-범위)

---

[Build and test](docs/development-workflow.md) · [Troubleshooting](docs/known_limitations.md) · [MIT license](LICENSE)

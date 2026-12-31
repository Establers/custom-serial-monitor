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

## AI plugins and skills

Open **Plugin** in the Windows app for [Codex, Claude Code or GitHub Copilot setup](docs/agent_plugins.md). Install **one plugin** where your agent runs. Each includes both skills.

| Agent runs on | Plugin | Skill to use |
| --- | --- | --- |
| Windows | `serial-monitor` | [`serial-monitor-control`](skills/serial-monitor-control/SKILL.md) works with local COM ports and explicitly shared terminals. |
| Linux or VS Code Remote-SSH | `serial-monitor-linux` | [`serial-monitor-ssh`](skills/serial-monitor-ssh/SKILL.md) uses a board [shared from Windows over SSH](docs/ssh-serial-agent.md). Requires Python 3 on Linux. |

For Linux, enable **Share serial over SSH** in Windows. The default share allows status and saved capture queries. Try this read-only prompt.

> Show the connection status and summarize the latest saved RX capture. Don’t send anything to the board.

**[Terminal access](skills/serial-monitor-control/references/terminal.md) is off by default.** The shield sets permissions for all local terminals under your Windows account until changed. Share individual terminals over SSH separately. Turn access off before entering secrets.

The [plugin ZIP](https://github.com/Establers/custom-serial-monitor/releases/latest/download/SerialMonitorPlugin.zip) bundles both plugins. For Windows clients without plugin support, [install](docs/agent_skills.md) the [standalone Windows skill](https://github.com/Establers/custom-serial-monitor/releases/latest/download/SerialMonitorSkills.zip).

## CLI and MCP

Use [serialctl and MCP](docs/ai_control.md) to capture RX, run sequences and check device responses through the Windows app. Run this in the app folder to list capabilities without sending data to a device.

```powershell
.\tools\serialctl.exe describe --json
```

---

[Build and test](docs/development-workflow.md) · [Troubleshooting](docs/known_limitations.md) · [MIT license](LICENSE)

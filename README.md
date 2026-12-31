# Serial Monitor

Capture UART logs, inspect HEX data, and test Modbus RTU devices on Windows. Open an SSH shell beside a serial console to watch boot messages during a remote reboot.

## Download

Windows 10 or 11 (x64) with Microsoft Edge WebView2 Runtime.

- [Installer](https://github.com/Establers/custom-serial-monitor/releases/latest/download/SerialMonitorSetup.exe) — Run the installer and open **Serial Monitor** from the Start menu.
- [Portable ZIP](https://github.com/Establers/custom-serial-monitor/releases/latest/download/SerialMonitorPortable.zip) — Extract the entire archive and run `SerialMonitor.WinUI.exe`.

The binaries are unsigned. Compare your download’s SHA-256 hash with the matching `.sha256` file on the [release page](https://github.com/Establers/custom-serial-monitor/releases/latest).

## First connection

Use the shield in the terminal toolbar to allow a plugin to operate a running CLI. **Ask every time**, **Read only** and **Read and type** apply to all terminals for this Windows account until changed. To share one tab with a connected Linux account, choose **Share via SSH** separately. Turn access off before entering secrets. See [terminal control](skills/serial-monitor-control/references/terminal.md).

1. Select the COM port, set the baud rate, and choose **Terminal** or **HEX**.
2. To capture the first byte, choose a folder in **Log** and start logging before connecting.
3. Connect and watch **RX** (received) and **TX** (sent). Use `Ctrl+F` to search or `Ctrl+T` to open another tab.

To build firmware alongside the UART output, choose **+ → Terminal**, select a terminal type and project folder, then click **Open**. Leave the folder blank to start in the Serial Monitor application directory. The tab name defaults to the selected terminal type. The app detects PowerShell 7, Windows PowerShell, Command Prompt, Git Bash and WSL. On the terminal toolbar, **+** opens the default terminal. The arrow beside it lets you open another terminal or change the default for Serial Monitor. Closing a running tab stops its attached console programs.

Review logs for secrets before sharing them.

In HEX mode, select 1–8 complete bytes in one RX or HEX TX entry. Release to compare LE and BE integers. A negative signed value appears in parentheses. Hold `Shift` for details, including Float32 for 4 bytes and Float64 for 8 bytes. Copy still returns the original text.

Drag across multiple HEX log entries to see the byte count and the time difference (Δt) between the first and last entries. Equal timestamps show 0ms. A single wrapped entry shows no Δt.

To reuse a command with different values, choose **+** next to TX and enable **Prompt for variables before sending**. Try `set fan {RPM}` in Terminal or `AA 55 {ID} 03 {DATA} FF` in HEX. Click the saved command or use its shortcut, enter the values and check the preview before sending. Repeated names share one value. The TX log contains the actual command sent. Interactive commands require the Windows app.

<a id="ai-skill-install"></a>
<a id="ai-plugin-install"></a>

For an agent running on Linux or VS Code Remote-SSH, choose **Plugin → Linux plugin** in the Windows app. Install `serial-monitor-linux` once on that agent host with Codex CLI, Claude Code or Copilot CLI. Both skills are included. Choose **Share serial over SSH** when you need the board, then ask “Check the firmware version of the board shared through Serial Monitor.” Linux needs Python 3. [Serial sharing guide (Korean)](docs/ssh-serial-agent.md)

[Full guide (Korean)](README.ko.md) · [SSH & SFTP](docs/ssh-sftp.md) · [CLI & AI plugins](docs/agent_plugins.md) · [Build and test](docs/development-workflow.md) · [MIT license](LICENSE)

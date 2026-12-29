# Serial Monitor

Capture UART logs, inspect HEX data, and test Modbus RTU devices on Windows. Open an SSH shell beside a serial console to watch boot messages during a remote reboot.

## Download

Windows 10 or 11 (x64) with Microsoft Edge WebView2 Runtime.

- [Installer](https://github.com/Establers/custom-serial-monitor/releases/latest/download/SerialMonitorSetup.exe) — Run the installer and open **Serial Monitor** from the Start menu.
- [Portable ZIP](https://github.com/Establers/custom-serial-monitor/releases/latest/download/SerialMonitorPortable.zip) — Extract the entire archive and run `SerialMonitor.WinUI.exe`.

The binaries are unsigned. Compare your download’s SHA-256 hash with the matching `.sha256` file on the [release page](https://github.com/Establers/custom-serial-monitor/releases/latest).

## First connection

1. Select the COM port, set the baud rate, and choose **Terminal** or **HEX**.
2. To capture the first byte, choose a folder in **Log** and start logging before connecting.
3. Connect and watch **RX** (received) and **TX** (sent). Use `Ctrl+F` to search or `Ctrl+T` to open another tab.

Review logs for secrets before sharing them.

<a id="ai-skill-install"></a>
<a id="ai-plugin-install"></a>

Working in a Linux terminal or VS Code Remote-SSH? On the connected serial tab, choose **Plugin → Share serial over SSH** and connect to the same Linux host and account. You can copy the prompt into an existing agent chat. Linux needs Python 3. Windows does not need an SSH server. [Serial sharing guide (Korean)](docs/ssh-serial-agent.md)

[Full guide (Korean)](README.ko.md) · [SSH & SFTP](docs/ssh-sftp.md) · [CLI & AI plugins](docs/agent_plugins.md) · [Build and test](docs/development-workflow.md) · [MIT license](LICENSE)

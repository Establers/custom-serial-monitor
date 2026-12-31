# Serial Monitor for Linux

Install `serial-monitor-linux@serial-monitor-tools` once in the agent running
on the Linux host. Both `serial-monitor-ssh` and `serial-monitor-control` are
included. No separate skill install or automatic MCP connection is needed.
Use the SSH skill and the Linux client's `describe --summary` for the tools
actually granted. Optional sharing includes Terminal and HEX rules, quick commands
and current-session statistics. Windows terminal tabs are never shared. Explicit full control enables the serial MCP
tool set on one tab, including switching COM ports, control lines, sequences and
Modbus. Full control remains active after a COM disconnect. Stop sharing when done.
See the [command matrix](https://github.com/Establers/custom-serial-monitor/blob/main/docs/automation-compatibility.md).

In Windows Serial Monitor, connect the board and select **Plugin → Share serial
over SSH**. Use the same Linux account as your agent. The app supplies the
Python 3 client. Start a new chat and ask “Check the board firmware version
over the shared serial port.” The exact device command comes from your board
documentation or firmware. New captures and sending need explicit permission
in Windows. Only one client can hold a share at a time.

See [setup and troubleshooting](https://github.com/Establers/custom-serial-monitor/blob/main/docs/ssh-serial-agent.md).
For local Windows agents choose `serial-monitor` instead.

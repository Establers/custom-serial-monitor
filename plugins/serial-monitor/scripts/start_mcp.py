"""Select the transport on the agent host, including WSL and Remote-SSH."""
import json
import os
from pathlib import Path
import subprocess
import sys


HERE = Path(__file__).resolve().parent
GUIDE = "serial-monitor://linux/ssh"


def linux_response(method, params):
    # Each SSH share accepts a single client. Discovery must work before
    # sharing and must never occupy the socket needed by the CLI or user MCP.
    if method == "initialize":
        version = params.get("protocolVersion")
        return {
            "protocolVersion": version if version in (
                "2024-11-05", "2025-03-26", "2025-06-18", "2025-11-25") else "2025-06-18",
            "capabilities": {"resources": {}},
            "serverInfo": {"name": "serial-monitor", "version": json.loads(
                (HERE.parent / "plugin.json").read_text(encoding="utf-8"))["version"]},
            "instructions": "On Linux use the serial-monitor-ssh skill and the shared Python CLI "
                            "or an explicitly connected SSH MCP. Do not launch Windows tools.",
        }
    if method == "ping":
        return {}
    if method == "resources/list":
        return {"resources": [{"uri": GUIDE, "name": "Serial Monitor over SSH", "mimeType": "text/markdown"}]}
    if method == "resources/templates/list":
        return {"resourceTemplates": []}
    if method == "resources/read" and params.get("uri") == GUIDE:
        text = (HERE.parent / "skills/serial-monitor-ssh/SKILL.md").read_text(encoding="utf-8")
        return {"contents": [{"uri": GUIDE, "mimeType": "text/markdown", "text": text}]}
    if method == "tools/list":
        return {"tools": []}
    return None


def serve_linux_guide():
    while True:
        line = sys.stdin.buffer.readline(128 * 1024 + 1)
        if not line:
            return 0
        if len(line) > 128 * 1024:
            return 1
        try:
            message = json.loads(line)
        except (ValueError, RecursionError):
            return 1
        if not isinstance(message, dict) or "id" not in message:
            continue
        params = message.get("params", {})
        result = linux_response(message.get("method"), params if isinstance(params, dict) else {})
        reply = {"jsonrpc": "2.0", "id": message["id"]}
        if result is None:
            reply["error"] = {"code": -32601, "message": "Use the dedicated SSH client on Linux."}
        else:
            reply["result"] = result
        print(json.dumps(reply), flush=True)


if __name__ == "__main__":
    if sys.platform == "win32":
        # Inherit the original byte streams. Keep CLI selection, permissions,
        # lifetime and compatibility checks in the existing Windows launcher.
        shell = Path(os.environ["SystemRoot"]) / "System32/WindowsPowerShell/v1.0/powershell.exe"
        sys.exit(subprocess.call([str(shell), "-NoLogo", "-NoProfile", "-NonInteractive",
                                  "-ExecutionPolicy", "Bypass", "-File", str(HERE / "Start-SerialMonitorMcp.ps1")],
                                 stdin=sys.stdin, stdout=sys.stdout, stderr=sys.stderr,
                                 creationflags=subprocess.CREATE_NO_WINDOW))
    if sys.platform.startswith("linux"):
        sys.exit(serve_linux_guide())
    sys.exit("Serial Monitor supports Windows and Linux only.")

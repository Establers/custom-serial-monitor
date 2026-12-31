"""Run a disposable Windows GUI and a WSL peer via a loopback SSH server."""
import asyncio
import json
import os
from pathlib import Path
import secrets
import shlex
import subprocess
import sys
import tempfile
import time

ROOT = Path(__file__).resolve().parents[1]
AGENT = ROOT / "SerialMonitor.Ssh" / "Agent"
MODE = "TERMINAL_ONLY = True\n"


def linux_peer():
    # Only use the fixed fixture source. stdout belongs to the relay.
    source = (MODE + (AGENT / "client.py").read_text(encoding="utf-8")).encode()
    relay = "CLIENT_SOURCE = " + repr(source) + "\n" + MODE + (AGENT / "relay.py").read_text(encoding="utf-8")
    with tempfile.TemporaryDirectory() as home:
        env = dict(os.environ, HOME=home)
        folder = Path(home) / ".cache/serial-monitor-terminal"
        cli = [sys.executable, "-IB", str(folder / "client-v2.py")]
        launcher = ROOT / "plugins/serial-monitor/scripts/linux-python.sh"
        listener = subprocess.Popen(["sh", str(launcher), "-I", "-u", "-c", relay], env=env)
        try:
            for _ in range(400):
                if (folder / "control.sock").is_socket():
                    break
                time.sleep(.01)

            def invoke(*args):
                proc = subprocess.run([*cli, "terminal", *args], env=env, cwd=home, capture_output=True, timeout=10)
                assert proc.returncode == 0, (proc.stdout, proc.stderr)
                return json.loads(proc.stdout)["data"]

            row, = invoke("list")["terminals"]
            terminal = row["terminalId"]
            assert row["allowInput"]
            first = invoke("read", "--terminal", terminal)
            assert first["canInput"] and "Type ? for help" in "\n".join(first["screen"]["lines"])
            invoke("input", "--terminal", terminal, "--revision", first["revision"], "--request-id", "help",
                   "--text", "?", "--enter")
            with subprocess.Popen([*cli, "mcp"], stdin=subprocess.PIPE, stdout=subprocess.PIPE, env=env, cwd=home) as peer:
                def rpc(method, params, seq):
                    packet = dict(jsonrpc="2.0", method=method, params=params)
                    if seq:
                        packet["id"] = seq
                    peer.stdin.write(json.dumps(packet).encode() + b"\n")
                    peer.stdin.flush()
                    if seq:
                        return json.loads(peer.stdout.readline())["result"]

                instructions = rpc("initialize", {"protocolVersion": "2025-06-18"}, 1)["instructions"]
                assert "serial_terminal_read" in instructions and "serial_list_captures" not in instructions
                rpc("notifications/initialized", {}, 0)
                tools = {item["name"] for item in rpc("tools/list", {}, 2)["tools"]}
                assert tools == {"serial_get_capabilities", "serial_terminal_list", "serial_terminal_read", "serial_terminal_input"}
                assert rpc("tools/call", dict(name="serial_get_status", arguments={}), 3)["isError"]
                other = dict(terminalId="instance-" + "a" * 32)
                assert rpc("tools/call", dict(name="serial_terminal_read", arguments=other), 4)["isError"]

                def call(verb, seq, **args):
                    result = rpc("tools/call", dict(name="serial_terminal_" + verb,
                                 arguments=dict(terminalId=terminal, **args)), seq)
                    assert not result["isError"], result
                    return result["structuredContent"]["data"]

                screen = call("read", 5, after=first["revision"], waitMs=2000)
                assert any("Version" in line for line in screen["screen"]["lines"])
                for i, action in enumerate([{"key": "Down"}, {"key": "Enter"},
                                            {"text": "리눅스", "enter": True}, {"key": "Escape"}]):
                    rev = screen["revision"]
                    assert call("input", 6 + 2*i, revision=rev, requestId=f"test-{i}", **action)["written"]
                    screen = call("read", 7 + 2*i, after=rev, waitMs=2500)
                    if i == 1:
                        assert "Firmware v7.42" in screen["screen"]["lines"]
                    if i == 2:
                        assert any("Saved label = 리눅스" in line for line in screen["screen"]["lines"])
                assert any("FieldBench finished" in line for line in screen["screen"]["lines"])
                peer.stdin.close()
                peer.wait(timeout=5)
            print("COMPLETE", file=sys.stderr, flush=True)
            listener.wait(timeout=20)
        finally:
            if listener.poll() is None:
                listener.terminate()
                listener.wait(timeout=5)


async def windows_host(app):
    import asyncssh
    password = secrets.token_hex()
    key = asyncssh.generate_private_key("ssh-ed25519")

    class Server(asyncssh.SSHServer):
        def password_auth_supported(self):
            return True

        def validate_password(self, username, supplied):
            return username == "test" and supplied == password

    async def pump(reader, writer):
        try:
            while chunk := await reader.read(32768):
                writer.write(chunk)
                await writer.drain()
        finally:
            writer.write_eof()

    async def serve(process):
        if not process.command:
            process.stdout.write(b"terminal sharing test\r\n")
            while True:
                try:
                    if not await process.stdin.read(4096):
                        break
                except asyncssh.TerminalSizeChanged:
                    continue
            return
        # Reject any command except the exact embedded terminal-only bootstrap.
        args = shlex.split(process.command)
        launcher = (ROOT / "plugins/serial-monitor/scripts/linux-python.sh").read_text(encoding="utf-8")
        assert args[:7] == ["sh", "-c", launcher, "serial-monitor-relay", "-I", "-u", "-c"] and len(args) == 8
        header, body = args[7].split(".encode()\n", 1)
        for file, actual in [("client.py", json.loads(header.removeprefix("CLIENT_SOURCE = "))), ("relay.py", body)]:
            assert actual == MODE + (AGENT / file).read_text(encoding="utf-8")
        peer = await asyncio.create_subprocess_exec("wsl.exe", "--exec", "python3", "-IB",
            "scripts/test_ssh_terminal.py", cwd=ROOT, stdin=asyncio.subprocess.PIPE, stdout=asyncio.subprocess.PIPE,
            stderr=asyncio.subprocess.PIPE)
        up = asyncio.create_task(pump(peer.stdout, process.stdout))
        down = asyncio.create_task(pump(process.stdin, peer.stdin))
        try:
            while line := await asyncio.wait_for(peer.stderr.readline(), 60):
                if line.strip() == b"COMPLETE":
                    (root / "complete").touch()
                else:
                    print(line.decode(errors="replace").rstrip(), file=sys.stderr)
            if await asyncio.wait_for(peer.wait(), 5):
                (root / "failed").touch()
        finally:
            if peer.returncode is None:
                peer.kill()
                await peer.wait()
            for task in (up, down):
                task.cancel()
            await asyncio.gather(up, down, return_exceptions=True)

    with tempfile.TemporaryDirectory() as tmp:
        root = Path(tmp)
        async with await asyncssh.create_server(Server, "127.0.0.1", 0, server_host_keys=[key], encoding=None,
                                               line_editor=False, process_factory=serve) as server:
            env = dict(os.environ, SM_TEST_TERMINAL_PORT=str(server.get_port()), SM_TEST_TERMINAL_ROOT=tmp,
                       SM_TEST_TERMINAL_PASSWORD=password, SM_TEST_TERMINAL_PIN=key.get_fingerprint())
            test = await asyncio.create_subprocess_exec("pwsh", "-NoProfile", "-File", "scripts/test_tabs_native.ps1",
                "-AppPath", str(app), "-TerminalControl", env=env, cwd=ROOT)
            return await test.wait()


if __name__ == "__main__":
    if sys.platform.startswith("linux"):
        linux_peer()
    else:
        raise SystemExit(asyncio.run(windows_host(Path(sys.argv[1]).resolve(strict=True))))

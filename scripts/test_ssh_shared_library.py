"""Windows + WSL integration. Local AsyncSSH server, real Python relay/client and
serialctl MCP worker, simulated GUI/serial device. Never execute SSH input."""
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


def linux_peer():
    source = ((AGENT / "client.py").read_text(encoding="utf-8")).encode()
    relay = "CLIENT_SOURCE = " + repr(source) + "\n" + (AGENT / "relay.py").read_text(encoding="utf-8")
    with tempfile.TemporaryDirectory() as home:
        env = dict(os.environ, HOME=home)
        launcher = ROOT / "plugins/serial-monitor/scripts/linux-python.sh"
        listener = subprocess.Popen(["sh", str(launcher), "-I", "-u", "-c", relay], env=env)
        folder = Path(home) / ".cache/serial-monitor-ssh"
        cli = [sys.executable, "-I", str(folder / "client-v2.py")]

        def invoke(*args):
            proc = subprocess.run([*cli, *args], env=env, cwd=home, capture_output=True, timeout=15)
            if proc.returncode:
                raise RuntimeError((proc.stdout, proc.stderr))
            response = json.loads(proc.stdout)
            assert response["success"], response
            return response["data"]

        try:
            for _ in range(200):
                if (folder / "control.sock").is_socket():
                    break
                time.sleep(.01)
            state = invoke("status")
            assert state["shareLibrary"] and state["fullControl"] and not state["readOnly"] and state["port"] == "COM7"
            pin = ["--target", state["target"]]
            tools = invoke("describe", "--summary")["toolNames"]
            assert len(tools) == invoke("doctor")["toolCount"]
            assert len(invoke("instances")["instances"]) == 1
            assert "serial_disconnect" in tools
            assert "serial_command_apply" in tools and "serial_rule_apply" in tools
            assert "COM7" in invoke(*pin, "ports")["ports"]
            lease = invoke(*pin, "reserve", "--port", "COM7", "--ttl-seconds", "120")["reservationId"]
            owner = ["--reservation-id", lease]
            status = invoke(*pin, "reservation", "--port", "COM7")
            assert status["reserved"] and lease not in json.dumps(status)
            denied = subprocess.run([*cli, *pin, "send", "--hex", "FF"], env=env, cwd=home,
                                    capture_output=True, timeout=15)
            assert denied.returncode and json.loads(denied.stdout)["error"]["code"] == "device_reserved"
            assert invoke(*pin, "mode", "--set", "hex", *owner)["mode"] == "hex"
            assert invoke(*pin, "configure", "--baud", "57600", *owner)["baudRate"] == 57600
            assert invoke(*pin, "lines", "--dtr", "on", *owner)["dtr"] == "ON"
            assert invoke(*pin, "lines")["dtr"] == "ON"
            frame = invoke("modbus", "build", "--unit", "1", "--function", "3", "--address", "0", "--quantity", "1")
            assert frame["request"]["hex"] == "010300000001840A"
            assert invoke("modbus", "decode", "--request-hex", "010300000001840A",
                          "--response-hex", "010302002A399B")["response"]["values"] == [42]
            params = ["--unit", "1", "--address", "0", "--duration-ms", "60", *owner]
            assert invoke(*pin, "modbus", "read", *params, "--function", "3", "--quantity", "1")["response"]["values"] == [42]
            invoke(*pin, "modbus", "write", *params, "--function", "6", "--value", "42",
                   "--local-echo", "false", "--confirm", "true")
            invoke(*pin, "send", "--hex", "AA 55", *owner)
            invoke(*pin, "request", "--text=  STATUS  ", "--ending", "none", "--duration-ms", "10", *owner)
            assert invoke(*pin, "release", "--port", "COM7", *owner)["released"]
            invoke(*pin, "capture", "--duration-ms", "10", "--request-id", "capture")
            assert not invoke(*pin, "cancel", "--request-id", "capture")["canceled"]
            definition = dict(name="probe", repeatCount=1, steps=[dict(command="PING", txMode="text", lineEnding="lf", captureMs=30000)])
            (Path(home) / "sequence.json").write_text(json.dumps(definition))
            invoke(*pin, "sequence", "save", "--file", "sequence.json")
            assert invoke(*pin, "sequence", "get", "--name", "probe")["name"] == "probe"
            assert "probe" in invoke(*pin, "sequence", "list")["sequences"]
            run = invoke(*pin, "sequence", "run", "--name", "probe")["runId"]
            assert invoke(*pin, "sequence", "status", "--run", run)["state"] == "running"
            invoke(*pin, "sequence", "cancel", "--run", run)
            for _ in range(10):
                ended = invoke(*pin, "sequence", "status", "--run", run)
                if ended["state"] != "running":
                    break
            assert ended["state"] == "canceled" and "rawFile" not in json.dumps(ended)
            assert invoke(*pin, "sequence", "delete", "--name", "probe")["deleted"]
            assert invoke(*pin, "rule", "test", "--mode", "hex", "--sample", "AA 55")["arguments"]["sample"] == "AA 55"
            assert invoke(*pin, "quick", "list", "--mode", "hex")["commands"] == []
            interactive = invoke(*pin, "quick", "list", "--name", "Interactive")
            entry, = interactive["commands"]
            assert entry["requiresInput"] and entry["command"] == "" and entry["template"] == "set fan {RPM}"
            denied = subprocess.run([*cli, *pin, "quick", "run", "--name", "Interactive", "--revision",
                                     interactive["revision"], "--request-id", "prompt-blocked", "--duration-ms", "10"],
                                    env=env, cwd=home, capture_output=True, timeout=15)
            assert denied.returncode, denied.stdout
            error = json.loads(denied.stdout)["error"]
            assert error["code"] == "command_requires_input" and "Nothing was sent" in error["message"], error
            assert not invoke(*pin, "captures", "--request-id", "prompt-blocked")["captures"]
            assert invoke(*pin, "events", "stats", "--last-minutes", "10")["arguments"]["lastMinutes"] == 10
            for kind, example in (("rule", "rule_batch_example.json"), ("quick", "quick_commands_example.json")):
                payload = (ROOT / "docs" / example).read_bytes()
                (Path(home) / "batch.json").write_bytes(payload)
                args = invoke(*pin, kind, "apply", "--file", "batch.json", "--dry-run")["arguments"]
                assert args["changes"] == json.loads(payload) and args["dryRun"]
                assert args["sessionGeneration"] == 1 and args["instanceId"] == state["instanceId"]
            for name in ("Echo", "Frame"):
                result = invoke(*pin, "quick", "run", "--name", name, "--revision", "a" * 64, "--duration-ms", "10")
                assert result["capture"]["sendStatus"] == "sent" and "rawFile" not in result["capture"]
                assert result["capture"]["requestId"]
            capture_id = result["capture"]["captureId"]
            assert invoke(*pin, "captures")["captures"]
            assert invoke(*pin, "read", "--capture-id", capture_id, "--format", "hex")["page"]["text"]
            assert invoke(*pin, "live", "--capture-id", capture_id)["page"]["text"]
            report = invoke(*pin, "export", "--capture", capture_id, "--out", "report.json")
            assert report == json.loads((Path(home) / "report.json").read_text())
            assert "rawFile" not in report["capture"]
            assert not invoke(*pin, "disconnect")["connected"]
            offline = invoke("status")
            assert offline["target"].endswith(":offline")
            assert invoke("--target", offline["target"], "connect", "--port", "COM8", "--baud", "57600")["connected"]
            old = subprocess.run([*cli, *pin, "request", "--hex", "00"], cwd=home, env=env, capture_output=True, timeout=10)
            assert old.returncode and b"connection changed" in old.stderr
            state = invoke("status")
            assert state["port"] == "COM8" and state["sessionGeneration"] == 2
            assert not invoke("--target", state["target"], "captures")["captures"]
            lease = invoke("--target", state["target"], "reserve", "--port", "COM8")["reservationId"]
            # Persistent MCP and one-shot CLI must see exactly the same tool set.
            with subprocess.Popen([*cli, "mcp"], stdin=subprocess.PIPE, stdout=subprocess.PIPE, env=env) as mcp:
                def rpc(method, params, seq=None):
                    msg = dict(jsonrpc="2.0", method=method, params=params)
                    if seq:
                        msg["id"] = seq
                    mcp.stdin.write(json.dumps(msg).encode() + b"\n")
                    mcp.stdin.flush()
                    if seq:
                        return json.loads(mcp.stdout.readline())["result"]
                rpc("initialize", {"protocolVersion": "2025-06-18"}, 1)
                rpc("notifications/initialized", {})
                assert tools == [t["name"] for t in rpc("tools/list", {}, 2)["tools"]]
                assert not any(tool.startswith("serial_terminal_") for tool in tools)
                denied = rpc("tools/call", dict(name="serial_terminal_list", arguments={}), 91)
                assert denied["isError"] and not denied["structuredContent"]["success"]
                args = {k: state[k] for k in ("instanceId", "port", "sessionGeneration")}
                stats = rpc("tools/call", dict(name="serial_event_stats", arguments=args), 3)
                assert stats["structuredContent"]["success"]
                args["reservationId"] = lease
                renewed = rpc("tools/call", dict(name="serial_reserve", arguments=args), 4)
                assert renewed["structuredContent"]["data"]["renewed"]
                released = rpc("tools/call", dict(name="serial_release", arguments=args), 5)
                assert released["structuredContent"]["data"]["released"]
                mcp.stdin.close()
                mcp.wait(timeout=5)
        finally:
            listener.terminate()
            listener.wait(timeout=5)


async def windows_host():
    import asyncssh
    password = secrets.token_hex()
    key = asyncssh.generate_private_key("ssh-ed25519")

    class Server(asyncssh.SSHServer):
        def password_auth_supported(self):
            return True

        def validate_password(self, username, supplied):
            return username == "test" and supplied == password

    async def pipe(source, destination):
        while data := await source.read(32768):
            destination.write(data)
            await destination.drain()

    async def serve(process):
        # Compare the embedded files to source, then run the fixed local fixture.
        args = shlex.split(process.command or "")
        launcher = (ROOT / "plugins/serial-monitor/scripts/linux-python.sh").read_text(encoding="utf-8")
        assert args[:7] == ["sh", "-c", launcher, "serial-monitor-relay", "-I", "-u", "-c"] and len(args) == 8
        header, relay = args[7].split(".encode()\n", 1)
        assert json.loads(header.removeprefix("CLIENT_SOURCE = ")) == (AGENT / "client.py").read_text(encoding="utf-8")
        assert relay == (AGENT / "relay.py").read_text(encoding="utf-8")
        runner = sys.argv[1:] or ["wsl.exe", "--exec"]
        peer = await asyncio.create_subprocess_exec(*runner, "python3", "-IB", "scripts/test_ssh_shared_library.py",
            cwd=ROOT, stdin=asyncio.subprocess.PIPE, stdout=asyncio.subprocess.PIPE)
        up = asyncio.create_task(pipe(peer.stdout, process.stdout))
        down = asyncio.create_task(pipe(process.stdin, peer.stdin))
        try:
            if await asyncio.wait_for(peer.wait(), 70):
                process.exit(1)
                return
            (root / "complete").touch()
            await down
        finally:
            if peer.returncode is None:
                peer.kill()
                await peer.wait()
            up.cancel()
            down.cancel()
            await asyncio.gather(up, down, return_exceptions=True)

    with tempfile.TemporaryDirectory() as tmp:
        root = Path(tmp)
        async with await asyncssh.create_server(Server, "127.0.0.1", 0, server_host_keys=[key],
                encoding=None, line_editor=False, process_factory=serve) as server:
            env = dict(os.environ, SM_TEST_LIBRARY_ROOT=tmp, SM_TEST_LIBRARY_PORT=str(server.get_port()),
                       SM_TEST_LIBRARY_PASSWORD=password, SM_TEST_LIBRARY_PIN=key.get_fingerprint())
            test = await asyncio.create_subprocess_exec("dotnet", "test", "SerialMonitor.Core.Tests", "-c", "Release",
                "--no-build", "--filter", "FullyQualifiedName~SshSharedLibraryLinuxClientThroughRealWorker", cwd=ROOT, env=env)
            return await test.wait()


if __name__ == "__main__":
    if sys.platform.startswith("linux"):
        linux_peer()
    else:
        raise SystemExit(asyncio.run(windows_host()))

"""Opt-in Windows terminal exercises. Codex uses an isolated home and a synthetic localhost response."""
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import threading
import time
from contextlib import contextmanager
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer


@contextmanager
def fixture_home(root):
    temporary = tempfile.TemporaryDirectory(dir=root / "artifacts", prefix="cli-")
    try:
        yield temporary.name
    finally:
        # Windows can briefly retain a directory handle after the child exits.
        # Only repeat cleanup of this fixture, never the terminal input.
        for retry in range(21):
            try:
                temporary.cleanup()
                break
            except OSError as error:
                if retry == 20 or getattr(error, "winerror", None) not in (32, 33, 145):
                    raise
                time.sleep(.25)


class Fixture(BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass

    def do_POST(self):
        if self.path != "/v1/responses":
            self.send_error(404)
            return
        size = int(self.headers.get("Content-Length", 0))
        if not 0 < size < 2**20:
            self.send_error(400)
            return
        payload = json.loads(self.rfile.read(size))
        if "SM-CHECK 한글 터미널" not in json.dumps(payload.get("input"), ensure_ascii=False):
            self.send_error(400)
            return
        self.server.exercised.set()
        self.send_response(200)
        self.send_header("Content-Type", "text/event-stream")
        self.end_headers()
        response = {"id": "resp_fixture", "object": "response", "model": "gpt-5.4", "output": []}
        item = {"id": "msg_fixture", "type": "message", "role": "assistant", "content": []}
        part = {"type": "output_text", "text": "", "annotations": []}

        def emit(kind, **event):
            data = json.dumps(dict(type=kind, **event), ensure_ascii=False).encode()
            self.wfile.write(b"event: " + kind.encode() + b"\ndata: " + data + b"\n\n")
            self.wfile.flush()

        emit("response.created", response=dict(response, status="in_progress"))
        emit("response.output_item.added", item=item, output_index=0)
        emit("response.content_part.added", part=part, output_index=0, content_index=0, item_id=item["id"])
        for chunk in ("LOCAL-", "RESPONSE", "  한글 확인"):
            part["text"] += chunk
            emit("response.output_text.delta", delta=chunk, item_id=item["id"], output_index=0, content_index=0)
        item["content"].append(part)
        emit("response.output_item.done", item=item, output_index=0)
        emit("response.completed", response=dict(response, status="completed", output=[item]))


def main():
    app = Path(sys.argv[1]).resolve(strict=True)
    root = Path(__file__).resolve().parent.parent
    with fixture_home(root) as directory, \
            ThreadingHTTPServer(("127.0.0.1", 0), Fixture) as server:
        server.exercised = threading.Event()
        threading.Thread(target=server.serve_forever, daemon=True).start()
        env = {k: v for k, v in os.environ.items() if not k.upper().startswith(("OPENAI_", "CODEX_", "CHATGPT_", "SERIAL_TABS_"))}
        home = Path(directory)
        config = home / "config.toml"
        config.write_text(f'''model = "gpt-5.4"
model_provider = "fixture"
check_for_update_on_startup = false
sandbox_mode = "read-only"
[features]
plugins = false
apps = false
[analytics]
enabled = false
[model_providers.fixture]
name = "Serial Monitor loopback"
base_url = "http://127.0.0.1:{server.server_port}/v1"
wire_api = "responses"
requires_openai_auth = false
''', encoding="utf-8")
        env.update(SERIAL_TABS_PROGRAMS="1", CODEX_HOME=directory, HISTFILE=str(home / "history"),
                   NODE_REPL_HISTORY=str(home / "node_history"), NO_PROXY="127.0.0.1,localhost")
        for key, cmd in [("SM_CODEX", "codex.exe"), ("SM_PYTHON", "python.exe"), ("SM_NODE", "node.exe"),
                         ("SM_PWSH", "pwsh.exe"), ("SM_GIT", "git.exe")]:
            exe = shutil.which(cmd)
            if not exe:
                raise RuntimeError(f"Install {cmd} to use the optional terminal fixture")
            env[key] = exe
        git = Path(env["SM_GIT"]).parents[1]
        env["SM_VIM"] = str((git / "usr/bin/vim.exe").resolve(strict=True))
        env["SM_BASH"] = str((git / "bin/bash.exe").resolve(strict=True))
        env.pop("TERM", None)
        try:
            result = subprocess.run(["pwsh", "-NoProfile", "-File", "scripts/test_tabs_native.ps1",
                                     "-AppPath", app, "-LocalTerminal"], cwd=root, env=env, timeout=210)
            if result.returncode:
                return result.returncode
            if not server.exercised.is_set():
                raise RuntimeError("The running CLI did not contact the test provider")
            print("PASS: Codex CLI completed a synthetic loopback request")
            return 0
        finally:
            server.shutdown()


if __name__ == "__main__":
    (Path(__file__).resolve().parent.parent / "artifacts").mkdir(exist_ok=True)
    raise SystemExit(main())

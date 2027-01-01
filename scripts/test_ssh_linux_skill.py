"""Linux-only tests of the embedded user-skill installer and CLI examples."""
import contextlib
import hashlib
import io
import json
import os
from pathlib import Path
import runpy
import shlex
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

if sys.platform.startswith("linux"):
    import fcntl

ROOT = Path(__file__).resolve().parents[1]
SKILL = ROOT / "skills" / "serial-monitor-ssh"
AGENT = ROOT / "SerialMonitor.Ssh" / "Agent"
INSTALLER = AGENT / "install_skill.py"
FILES = {"skill": "SKILL.md", "ui": "agents/openai.yaml"}


@unittest.skipUnless(sys.platform.startswith("linux"), "Linux account permissions and locks")
class LinuxSkillTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.home = Path(tmp.name)
        self.folder = self.home / ".agents/skills/serial-monitor-ssh"
        self.data = {key: (SKILL / name).read_text(encoding="utf-8") for key, name in FILES.items()}
        self.data["references"] = {p.name: p.read_text(encoding="utf-8")
                                  for p in (SKILL / "references").glob("*.md")}
        self.guides = {name: text.encode() for name, text in self.data["references"].items()}
        self.payload = json.dumps(self.data).encode() + b"\n"

    def install(self, expected):
        result = subprocess.run([sys.executable, "-I", "-u", str(INSTALLER)], input=self.payload,
                                env=dict(os.environ, HOME=str(self.home)), capture_output=True,
                                timeout=5, check=True)
        self.assertEqual(result.stdout, ("serial-monitor-ssh:" + expected + "\n").encode())
        self.assertEqual(result.stderr, b"")

    def test_install_is_private_and_repeat_does_not_touch_files(self):
        self.install("installed")
        self.assertEqual(set(self.home.iterdir()), {self.home / ".agents"})
        self.assertEqual(self.folder.stat().st_mode & 0o777, 0o700)
        refs = self.folder / "references"
        self.assertEqual(refs.stat().st_mode & 0o777, 0o700)
        self.assertEqual({p.name for p in refs.iterdir()}, self.guides.keys())
        for name, contents in self.guides.items():
            guide = refs / name
            self.assertEqual(guide.stat().st_mode & 0o777, 0o600)
            self.assertEqual(guide.read_bytes(), contents)
            self.assertIn(f"(references/{name})", self.data["skill"])
        for key, name in FILES.items():
            file = self.folder / name
            self.assertEqual(file.stat().st_mode & 0o777, 0o600)
            self.assertEqual(file.read_bytes(), self.data[key].encode())
        original = (self.folder / "SKILL.md").stat()
        self.install("current")
        self.assertEqual(original.st_ino, (self.folder / "SKILL.md").stat().st_ino)
        self.assertEqual(original.st_mtime_ns, (self.folder / "SKILL.md").stat().st_mtime_ns)

    def test_default_plugin_never_launches_a_server_or_claims_a_share(self):
        plugin = ROOT / "plugins/serial-monitor"
        for name in ("mcp.json", "mcp.codex.json", ".mcp.json", "scripts/start_mcp.py"):
            self.assertFalse((plugin / name).exists(), name)
        for name in ("plugin.json", ".codex-plugin/plugin.json", ".claude-plugin/plugin.json"):
            self.assertNotIn("mcpServers", json.loads((plugin / name).read_text(encoding="utf-8")))
        self.assertTrue((plugin / "scripts/linux-python.sh").is_file())

    def test_unknown_skill_and_extra_files_are_preserved(self):
        self.install("installed")
        for key, name in FILES.items():
            file = self.folder / name
            file.write_bytes(b"user edits")
            self.install("conflict")
            self.assertEqual(file.read_bytes(), b"user edits")
            file.write_bytes(self.data[key].encode())
        extra = self.folder / "local"
        extra.write_bytes(b"mine")
        self.install("conflict")
        self.assertEqual(extra.read_bytes(), b"mine")

    def test_destinations_are_isolated_and_unknown_values_are_rejected(self):
        self.payload = json.dumps(dict(self.data, destination="claude")).encode() + b"\n"
        self.install("installed")
        self.install("current")
        claude = self.home / ".claude/skills/serial-monitor-ssh/SKILL.md"
        self.assertEqual(claude.read_text(encoding="utf-8"), self.data["skill"])
        self.assertEqual((claude.parent / "references/terminal.md").read_bytes(), self.guides["terminal.md"])
        self.assertFalse(self.folder.exists())
        claude.write_bytes(b"my command notes")
        self.install("conflict")
        self.payload = json.dumps(dict(self.data, destination="agents")).encode() + b"\n"
        self.install("installed")
        self.assertEqual(claude.read_bytes(), b"my command notes")
        self.assertTrue(self.folder.exists())
        for target in ("other", ".claude", "../traversal"):
            result = subprocess.run([sys.executable, "-I", str(INSTALLER)],
                                    input=json.dumps(dict(self.data, destination=target)).encode() + b"\n",
                                    env=dict(os.environ, HOME=str(self.home)), capture_output=True, timeout=5)
            self.assertNotEqual(result.returncode, 0)

    def test_released_skill_digests_remain_upgradable(self):
        installer = runpy.run_path(str(INSTALLER))
        self.assertIn("dcc4f7a2649a1062b69ae571586c7948b5c9bf9543d5e1f4eb60d7f404299016",
                      installer["PREVIOUS_GUIDES"]["firmware-notes.md"])
        for name, digest in {
            "firmware-notes.md": "c2a1e24f118868e0bc46b05c52846c187de1fa57e63a33c1967a0c997f206faf",
            "serial.md": "cf3e3f60d2c43018f2398e8bfd6aa578a60f462a487c4ed9cd790dccff5fbde4",
        }.items():
            self.assertIn(digest, installer["PREVIOUS_GUIDES"][name])
        self.assertIn("a9c4e59c373ed8b5f361b1e7d7eceeab7f1ab0929f8d4fdbe5f358a53ee8a3fe",
                      installer["PREVIOUS_UI"])
        self.assertTrue({
            "110610df3459da7ff2795bd9abe746790dc44fe9003a7e24f8c2c422211b6e2f",
            "5bed938f1c31a74cbfb7d16749465a6f6f34266a8b5427953c7196d3d303e746",
            "e2435f84cefe1b4d78ea3a55bed2f228e4bd7b487ecf6b90dcc48ec5b26bf9d6",
            "55bbf918c933581d8bd4fa15cc120b2acef8dc77bd739b7fc6bbc24568b1f363",
            "97fcf81f7d660fe8d4f0d0c738d2033adcf34f693909323df31cc5d951de7fe1",
            "005b07b09305d3bf2673292bbdef8c90d20e55cd7006b2895beeaa7844aa4d45",
            "2dd3d47415d4faead5b7855e2825fc590dc25f21d91d1733682834361614ab7d",
            "46ce1ebe8651bc6e9161c22a008a923510a537c4d9300a6067e1925c773d1416",
            "41bdc1298189546010cc951b59f2f5b5dd7d24cdeba57dce3032982cf19e055e",
            "247f296441eb899d74c309a2a908ea29eb347bf46205460f3a43e1773d105585",
            "eb53b6b7fa1ce2d0bf96dfff536570388583505020fac58c3d7fa2b3ce354061",
            "f6abe9aa46b1aee4804bcb4043b549c6691253a8b88111d5014791f9d684706c",
            "0d124ca38dc7371b772197b2d5e2605458029f8f89f539aaf36133070b99f3d6",
            "e786dc1f4e6c08daff2c9d3076fb889845946aa06a58467cbeaa92ee3654ba11",
        }.issubset(installer["PREVIOUS"]))

    def test_paired_upgrade_validates_both_files_and_recovers_after_interruption(self):
        self.install("installed")
        install = runpy.run_path(str(INSTALLER))["install"]
        skill = self.folder / FILES["skill"]
        ui = self.folder / FILES["ui"]
        old_skill, old_ui = b"previous skill\n", b"previous UI\n"
        args = self.data["skill"].encode(), self.data["ui"].encode(), self.guides
        replace = os.replace

        def interrupt_ui(source, target):
            if target == ui:
                raise OSError("metadata publish interrupted")
            replace(source, target)

        with patch.dict(os.environ, HOME=str(self.home)), patch.dict(
                install.__globals__, PREVIOUS={hashlib.sha256(old_skill).hexdigest()},
                PREVIOUS_UI={hashlib.sha256(old_ui).hexdigest()}):
            for body, metadata in [(b"custom body", old_ui), (old_skill, b"custom UI")]:
                skill.write_bytes(body)
                ui.write_bytes(metadata)
                self.assertEqual(install(*args), "conflict")
                self.assertEqual((skill.read_bytes(), ui.read_bytes()), (body, metadata))
            skill.write_bytes(old_skill)
            ui.write_bytes(old_ui)
            with patch("os.replace", side_effect=interrupt_ui), self.assertRaises(OSError):
                install(*args)
            self.assertEqual((skill.read_bytes(), ui.read_bytes()), (args[0], old_ui))
            self.assertEqual(install(*args), "updated")
            self.assertEqual((skill.read_bytes(), ui.read_bytes()), args[:2])
            self.install("current")

    def test_legacy_upgrade_publishes_guides_first_and_resumes_without_overwriting_edits(self):
        install = runpy.run_path(str(INSTALLER))["install"]
        skill = self.folder / "SKILL.md"
        ui = self.folder / "agents/openai.yaml"
        ui.parent.mkdir(parents=True)
        ui.write_bytes(self.data["ui"].encode())
        old = b"legacy skill\n"
        skill.write_bytes(b"user edits")
        self.install("conflict")
        refs = self.folder / "references"
        self.assertFalse(refs.exists())
        skill.write_bytes(old)
        args = self.data["skill"].encode(), ui.read_bytes(), self.guides
        with patch.dict(os.environ, HOME=str(self.home)), patch.dict(
                install.__globals__, PREVIOUS={hashlib.sha256(old).hexdigest()}):
            with patch("os.replace", side_effect=OSError("interrupted")), self.assertRaises(OSError):
                install(*args)
            self.assertEqual(skill.read_bytes(), old)
            self.assertEqual({p.name: p.read_bytes() for p in refs.iterdir()}, self.guides)
            terminal = refs / "terminal.md"
            terminal.write_bytes(b"custom")
            self.assertEqual(install(*args), "conflict")
            self.assertEqual(terminal.read_bytes(), b"custom")
            self.assertEqual(skill.read_bytes(), old)
            terminal.write_bytes(self.guides["terminal.md"])
            self.assertEqual(install(*args), "updated")
        self.install("current")
        (refs / "extra.md").write_bytes(b"mine")
        self.install("conflict")
        self.assertEqual((refs / "extra.md").read_bytes(), b"mine")

    def test_unexpected_guide_names_and_links_are_rejected(self):
        for name in ("../outside.md", "extra.md"):
            guides = dict(self.data["references"])
            guides[name] = guides.pop("serial.md")
            result = subprocess.run([sys.executable, "-I", str(INSTALLER)],
                                    input=json.dumps(dict(self.data, references=guides)).encode() + b"\n",
                                    env=dict(os.environ, HOME=str(self.home)), capture_output=True, timeout=5)
            self.assertNotEqual(result.returncode, 0)
            self.assertFalse(self.folder.exists())
        self.install("installed")
        folder = self.folder / "references"
        outside = self.home / "outside"
        folder.rename(outside)
        folder.symlink_to(outside, target_is_directory=True)
        self.install("unsafe")
        self.assertTrue(folder.is_symlink())

    def test_unsafe_parent_and_links_are_rejected(self):
        outside = self.home / "outside"
        outside.mkdir()
        agents = self.home / ".agents"
        agents.symlink_to(outside, target_is_directory=True)
        self.install("unsafe")
        self.assertEqual(list(outside.iterdir()), [])
        agents.unlink()
        agents.mkdir()
        agents.chmod(0o777)
        self.install("unsafe")
        agents.chmod(0o700)
        self.install("installed")
        skill = self.folder / "SKILL.md"
        skill.unlink()
        sample = outside / "sample"
        sample.write_bytes(b"unrelated")
        skill.symlink_to(sample)
        self.install("unsafe")
        self.assertEqual(sample.read_bytes(), b"unrelated")
        self.assertTrue(skill.is_symlink())

    def test_busy_directory_and_invalid_payload_do_not_install(self):
        self.folder.parent.mkdir(parents=True, mode=0o700)
        descriptor = os.open(self.folder.parent, os.O_RDONLY | os.O_DIRECTORY)
        try:
            fcntl.flock(descriptor, fcntl.LOCK_EX)
            self.install("busy")
        finally:
            os.close(descriptor)
        for invalid in (self.payload[:-1], b"{}\n", b"x" * 65536 + b"\n"):
            result = subprocess.run([sys.executable, "-I", str(INSTALLER)], input=invalid,
                                    env=dict(os.environ, HOME=str(self.home)), capture_output=True, timeout=5)
            self.assertNotEqual(result.returncode, 0)
        self.assertFalse(self.folder.exists())

    def test_update_only_replaces_known_unmodified_version(self):
        self.install("installed")
        skill = self.folder / "SKILL.md"
        old = b"older test fixture\n"
        skill.write_bytes(old)
        self.install("conflict")
        install = runpy.run_path(str(INSTALLER))["install"]
        approved = {hashlib.sha256(old).hexdigest()}
        args = (self.data["skill"].encode(), self.data["ui"].encode(), self.guides)
        def fail_publish(source, destination):
            self.assertNotIn(self.folder, source.parents)
            self.assertEqual(destination, skill)
            raise OSError("injected publish failure")
        with patch.dict(os.environ, HOME=str(self.home)), patch.dict(install.__globals__, PREVIOUS=approved):
            with patch("os.replace", side_effect=fail_publish):
                with self.assertRaises(OSError):
                    install(*args)
            self.assertEqual(skill.read_bytes(), old)
            self.assertEqual(install(*args), "updated")
            self.assertEqual(skill.read_bytes(), args[0])
        self.install("current")

    def resolve_note(self, project, home=None):
        body = (self.folder / "references/firmware-notes.md").read_text(encoding="utf-8")
        lookup = body.split("```python\n", 1)[1].split("\n```", 1)[0]
        return subprocess.run([sys.executable, "-IB", "-", str(project)], input=lookup,
                              env=dict(os.environ, HOME=str(home or self.home)), cwd=self.home,
                              capture_output=True, text=True, timeout=5)

    def create_note_directory(self, path):
        # mkdir(parents=True) leaves intermediate permissions up to the host umask.
        folder = self.home
        for part in (".serial-monitor", "skills", "docs"):
            folder = folder / part
            folder.mkdir(mode=0o700)
        self.assertEqual(path.parent, folder)

    def test_note_lookup_requires_absolute_paths_and_a_private_destination(self):
        self.install("installed")
        project = self.home / "board"
        project.mkdir()
        alias = self.home / "board-link"
        alias.symlink_to(project, target_is_directory=True)
        result = self.resolve_note(project)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(self.resolve_note(alias).stdout, result.stdout)
        self.assertNotEqual(self.resolve_note("board").returncode, 0)
        self.assertNotEqual(self.resolve_note(project, ".").returncode, 0)
        linked_home = self.home / "home-link"
        linked_home.symlink_to(self.home, target_is_directory=True)
        self.assertNotEqual(self.resolve_note(project, linked_home).returncode, 0)
        path = Path(result.stdout.strip())
        self.create_note_directory(path)
        other = project / "user.md"
        other.write_bytes(b"original")
        other.chmod(0o600)
        os.link(other, path)
        self.assertNotEqual(self.resolve_note(project).returncode, 0)
        self.assertEqual(other.read_bytes(), b"original")
        path.unlink()
        path.write_bytes(b"private")
        path.chmod(0o644)
        self.assertNotEqual(self.resolve_note(project).returncode, 0)
        path.chmod(0o600)
        path.parent.chmod(0o777)
        self.assertNotEqual(self.resolve_note(project).returncode, 0)
        self.assertEqual(path.parent.stat().st_mode & 0o777, 0o777)
        path.parent.chmod(0o700)
        path.parents[1].chmod(0o770)
        self.assertNotEqual(self.resolve_note(project).returncode, 0)
        path.parents[1].chmod(0o700)
        self.assertEqual(self.resolve_note(project).stdout, result.stdout)

    def test_installed_note_lookup_is_stable_private_and_has_no_side_effects(self):
        self.install("installed")
        resolve = self.resolve_note
        root = self.home / "projects"
        first, second = [root / name / "board [test]" for name in ("A", "B")]
        first.mkdir(parents=True)
        second.mkdir(parents=True)

        before = set(self.home.rglob("*"))
        a = resolve(first)
        self.assertEqual(a.returncode, 0, a.stderr)
        path = Path(a.stdout.strip())
        self.assertEqual(path.parent, self.home / ".serial-monitor/skills/docs")
        key = hashlib.sha256(str(first.resolve()).encode()).hexdigest()[:16]
        self.assertEqual(path.name, f"board-test-{key}.md")
        self.assertEqual(resolve(first).stdout, a.stdout)
        b = resolve(second)
        self.assertEqual(b.returncode, 0, b.stderr)
        self.assertNotEqual(a.stdout, b.stdout)
        self.assertNotEqual(resolve(first, home=first).returncode, 0)
        self.assertEqual(before, set(self.home.rglob("*")))
        (self.home / ".serial-monitor").symlink_to(first, target_is_directory=True)
        self.assertNotEqual(resolve(first).returncode, 0)
        self.assertEqual(list(first.iterdir()), [])
        (self.home / ".serial-monitor").unlink()

        # Reuse the exact note across sessions. Neither a checkout note nor a
        # Windows-style index in the same account should trigger a migration.
        old = first / "docs/serial-monitor.md"
        index = self.home / "AppData/Local/SerialMonitor/Notes/INDEX.md"
        self.create_note_directory(path)
        for file in (old, index):
            file.parent.mkdir(parents=True)
        for file in (old, index, path):
            file.write_bytes(b"User notes\r\nProtocol and test evidence: " + file.name.encode())
            file.chmod(0o600)
        original = {p: (p.read_bytes(), p.stat().st_mtime_ns) for p in (old, index, path)}
        before = set(self.home.rglob("*"))
        self.assertEqual(resolve(first).stdout, a.stdout)
        self.assertEqual(resolve(second).stdout, b.stdout)
        self.install("current")
        self.assertEqual(before, set(self.home.rglob("*")))
        for file, evidence in original.items():
            self.assertEqual((file.read_bytes(), file.stat().st_mtime_ns), evidence)
        invalid = Path(b.stdout.strip())
        invalid.mkdir()
        self.assertNotEqual(resolve(second).returncode, 0)
        invalid.rmdir()
        invalid.symlink_to(old)
        self.assertNotEqual(resolve(second).returncode, 0)
        self.assertEqual(old.read_bytes(), original[old][0])

    def test_instructions_parse_and_preserve_shell_command_bytes(self):
        # Parse the actual examples with the actual CLI, without opening a socket.
        main = runpy.run_path(str(AGENT / "client.py"))["main"]
        command = '-help "board A"  $HOME $(test) | retain'
        rid = "d" * 32
        values = {"$COMMAND": command, "--text=$COMMAND": "--text=" + command,
                  "$PORT": "COM7", "$RID": rid, "$BOOT_ID": "boot", "$TEXT_ID": "text", "$HEX_ID": "hex",
                  "$TARGET": "instance-demo:3", "$CAPTURE_ID": "record", "$REQUEST_ID": "req", "$HEX": "00 FF"}
        calls = []
        self.install("installed")
        examples = "\n".join((self.folder / "references" / name).read_text(encoding="utf-8")
                             for name in ("firmware.md", "serial.md"))
        for line in examples.splitlines():
            if not line.startswith("python3 "):
                continue
            args = shlex.split(line)
            self.assertEqual(args[:3], ["python3", "-I", "$HOME/.cache/serial-monitor-ssh/client-v2.py"])
            argv = ["client-v2.py"] + [values.get(a, a) for a in args[3:]]
            with patch.object(sys, "argv", argv), patch.dict(main.__globals__,
                    connect=contextlib.nullcontext,
                    call=lambda _, op, params, target: calls.append((op, params, target))):
                main()
        self.assertTrue(any(op == "serial_get_status" for op, _, _ in calls))
        self.assertTrue(all(target == "instance-demo:3" for op, _, target in calls if op != "serial_get_status"))
        self.assertTrue(any(op == "serial_send_and_capture" and params["command"] == command
                            for op, params, _ in calls))
        self.assertTrue(any(op == "serial_list_captures" and params.get("requestId") == "req"
                            for op, params, _ in calls))
        self.assertTrue(any(op == "serial_read_capture" and params["captureId"] == "record"
                            for op, params, _ in calls))
        reservations = [p for op, p, _ in calls if op == "serial_reserve"]
        self.assertEqual([p.get("reservationId") for p in reservations], [None, rid])
        self.assertTrue(all(p["port"] == "COM7" for p in reservations))
        operations = [p for op, p, _ in calls if op in ("serial_capture_rx", "serial_send_and_capture")]
        self.assertEqual({p["requestId"] for p in operations}, {"boot", "text", "hex"})
        self.assertTrue(all(p["reservationId"] == rid for p in operations))
        by_mode = {p.get("txMode"): p for p in operations}
        self.assertEqual(by_mode["text"]["lineEnding"], "crlf")
        self.assertEqual((by_mode["hex"]["command"], by_mode["hex"]["lineEnding"]), ("00 FF", "none"))
        self.assertIn(("serial_release", {"port": "COM7", "reservationId": rid}, "instance-demo:3"), calls)

    def test_installed_terminal_examples_use_the_separate_client(self):
        self.install("installed")
        parse = runpy.run_path(str(AGENT / "client.py"))["parse"]
        guide = (self.folder / "references/terminal.md").read_text(encoding="utf-8")
        calls = []
        for line in guide.splitlines():
            if not line.startswith("terminal "):
                continue
            with patch.object(sys, "argv", ["client-v2.py", *shlex.split(line)]):
                with contextlib.redirect_stderr(io.StringIO()), self.assertRaises(SystemExit):
                    parse()
                with patch.dict(parse.__globals__, TERMINAL_ONLY=True):
                    tool, params, target = parse()
                    self.assertIsNone(target)
                    calls.append((tool, params))
        self.assertEqual([name for name, _ in calls], [
            "serial_terminal_list", "serial_terminal_read", "serial_terminal_input", "serial_terminal_read"])
        self.assertEqual(calls[2][1], {"terminalId": "ID", "revision": "REV", "requestId": "NEW_ID", "key": "Down"})
        self.assertEqual(calls[3][1]["after"], calls[2][1]["revision"])

    def test_every_documented_linux_verb_reaches_its_mcp_operation(self):
        parse = runpy.run_path(str(AGENT / "client.py"))["parse"]
        batch = self.home / "batch.json"
        batch.write_text('[{"op":"delete","name":"duplicate"}]')
        sequence = self.home / "sequence.json"
        sequence.write_text('{"name":"probe","repeatCount":1,"steps":[{"command":"test"}]}')
        extra = {
            "reserve": ["--port", "COM7", "--also", "COM8,COM9", "--ttl-seconds", "120", "--wait-ms", "5000"],
            "reservation": ["--port", "COM7"],
            "release": ["--port", "COM7", "--reservation-id", "b" * 32],
            "read --capture-id": ["capture"], "live --capture-id": ["capture"],
            "quick apply": ["--file", str(batch)], "rule apply": ["--file", str(batch)],
            "quick run": ["--id", "id", "--revision", "a" * 64],
            "connect": ["--port", "COM8", "--baud", "57600"], "configure": ["--baud", "115200"],
            "lines --dtr": ["off"], "mode --set": ["hex"],
            "send": ["--hex", "AA 55"], "request": ["--text", "status"],
            "cancel": ["--request-id", "unique"], "export": ["--capture", "cap"],
            "sequence save": ["--file", str(sequence)], "sequence cancel": ["--run", "run"],
            "modbus decode": ["--request-hex", "010300000001840A", "--response-hex", "010302002A399B"],
        }
        for verb in ("run", "get", "delete"):
            extra["sequence " + verb] = ["--name", "probe"]
        for verb in ("build", "read", "write"):
            payload = ["--function", "6", "--value", "42", "--confirm", "true", "--local-echo", "false"] if verb == "write" else ["--function", "3", "--quantity", "1"]
            extra["modbus " + verb] = ["--unit", "1", "--address", "0"] + payload
        table = (ROOT / "docs/automation-compatibility.md").read_text(encoding="utf-8")
        covered = set()
        for line in table.splitlines():
            if not line.startswith("| `serial_"):
                continue
            _, name, windows, command, _, scope, _ = [part.strip().strip("`") for part in line.split("|")]
            if name in {"serial_terminal_list", "serial_terminal_read", "serial_terminal_input"}:
                self.assertEqual((windows, "터미널 전용"), (command, scope))
                with patch.object(sys, "argv", ["client-v2.py", *shlex.split(windows)]), \
                        contextlib.redirect_stderr(io.StringIO()), self.assertRaises(SystemExit):
                    parse()
                flags = [] if command.endswith("list") else ["--terminal", "instance-test"]
                if command.endswith("input"):
                    flags.extend(["--revision", "revision", "--request-id", "test", "--key", "Enter"])
                with patch.object(sys, "argv", ["client-v2.py", *shlex.split(command), *flags]), \
                        patch.dict(parse.__globals__, TERMINAL_ONLY=True):
                    tool, _, target = parse()
                    self.assertEqual(name, tool)
                    self.assertIsNone(target)
                    self.assertIn(name, self.data["references"]["terminal.md"])
                    covered.add(name)
                continue
            with self.subTest(name=name), patch.object(sys, "argv", [
                    "client-v2.py", "--target", "instance-test:7", *shlex.split(command), *extra.get(command, [])]):
                tool, args, target = parse()
                self.assertEqual(name, tool)
                self.assertEqual("instance-test:7", target)
                self.assertIn(name, self.data["references"]["automation.md"])
                covered.add(name)
        self.assertTrue(covered)

    def test_reservation_id_stays_on_the_outer_request(self):
        parse = runpy.run_path(str(AGENT / "client.py"))["parse"]
        for position in ("before", "after"):
            for command in (["send", "--hex", "00 FF"], ["request", "--text", "ping"],
                            ["lines", "--rts", "off"], ["quick", "add", "--name", "q", "--hex", "00"],
                            ["rule", "add", "--keyword", "WARN", "--mode", "terminal"]):
                option = ["--reservation-id", "b" * 32]
                args = option + command if position == "before" else command + option
                with patch.object(sys, "argv", ["client", "--target", "instance-test:1", *args]):
                    _, data, _ = parse()
                    self.assertEqual("b" * 32, data["reservationId"])
                    self.assertNotIn("reservationId", str(data.get("changes")))

    def test_missing_pin_duplicate_flags_and_ambiguous_json_fail_before_connect(self):
        parse = runpy.run_path(str(AGENT / "client.py"))["parse"]
        target = ["--target", "instance-test:1"]
        for args in (["disconnect"], ["quick", "list"], ["rule", "delete", "--name", "test"],
                     ["sequence", "run", "--name", "test"], ["events"], target + ["lines", "--dtr", "on", "--rts", "on"],
                     target + ["quick", "add", "--name", "A", "--name", "B", "--hex", "01"],
                     target + ["quick", "add", "--name", "A", "--hex", "01", "--ending", "lf"]):
            with self.subTest(args=args), patch.object(sys, "argv", ["client-v2.py", *args]), contextlib.redirect_stderr(io.StringIO()):
                with self.assertRaises(SystemExit):
                    parse()
        batch = self.home / "duplicate.json"
        batch.write_text('[{"op":"add","op":"delete"}]')
        with patch.object(sys, "argv", ["client-v2.py", *target, "rule", "apply", "--file", str(batch)]):
            with self.assertRaises(ValueError):
                parse()
        payload = self.home / "payload.txt"
        payload.write_bytes(b" \tLine one\r\nLine two  ")
        with patch.object(sys, "argv", ["client-v2.py", *target, "quick", "add", "--name", "x", "--text-file", str(payload)]):
            self.assertEqual(parse()[1]["changes"][0]["command"].encode(), payload.read_bytes())


if __name__ == "__main__":
    unittest.main()

"""Linux-only tests of the embedded user-skill installer and CLI examples."""
import contextlib
import hashlib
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
        for key, name in FILES.items():
            file = self.folder / name
            self.assertEqual(file.stat().st_mode & 0o777, 0o600)
            self.assertEqual(file.read_bytes(), self.data[key].encode())
        original = (self.folder / "SKILL.md").stat()
        self.install("current")
        self.assertEqual(original.st_ino, (self.folder / "SKILL.md").stat().st_ino)
        self.assertEqual(original.st_mtime_ns, (self.folder / "SKILL.md").stat().st_mtime_ns)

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
        self.assertTrue({
            "0d124ca38dc7371b772197b2d5e2605458029f8f89f539aaf36133070b99f3d6",
            "e786dc1f4e6c08daff2c9d3076fb889845946aa06a58467cbeaa92ee3654ba11",
        }.issubset(runpy.run_path(str(INSTALLER))["PREVIOUS"]))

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
        args = (self.data["skill"].encode(), self.data["ui"].encode())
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

    def test_instructions_parse_and_preserve_shell_command_bytes(self):
        # Parse the actual examples with the actual CLI, without opening a socket.
        main = runpy.run_path(str(AGENT / "client.py"))["main"]
        command = '-help "board A"  $HOME $(test) | retain'
        values = {"$COMMAND": command, "--text=$COMMAND": "--text=" + command,
                  "$TARGET": "instance-demo:3", "$CAPTURE_ID": "record", "$REQUEST_ID": "req", "$HEX": "00 FF"}
        calls = []
        for line in self.data["skill"].splitlines():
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


if __name__ == "__main__":
    unittest.main()

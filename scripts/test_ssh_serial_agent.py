"""Linux-only offline checks for the two embedded SSH helpers (no SSH login or COM)."""
import os
import hashlib
import runpy
from pathlib import Path
import socket
import struct
import subprocess
import sys
import tempfile
import unittest

SOURCE = Path(__file__).resolve().parents[1] / "SerialMonitor.Ssh" / "Agent"


@unittest.skipUnless(sys.platform.startswith("linux"), "Linux Unix sockets and peer credentials")
class SerialAgentTests(unittest.TestCase):
    def setUp(self):
        home = tempfile.TemporaryDirectory()
        self.addCleanup(home.cleanup)
        self.folder = Path(home.name) / ".cache" / "serial-monitor-ssh"
        self.launcher = self.folder / "client-v2.py"
        self.address = self.folder / "control.sock"
        self.env = dict(os.environ, HOME=home.name)
        self.source = ("CLIENT_SOURCE = " + repr((SOURCE / "client.py").read_text().encode())
                       + "\n" + (SOURCE / "relay.py").read_text())

    def start(self):
        process = subprocess.Popen([sys.executable, "-I", "-u", "-c", self.source],
                                   stdin=subprocess.PIPE, stdout=subprocess.PIPE, env=self.env)

        def close():
            if process.poll() is None:
                process.kill()
            process.communicate(timeout=5)

        self.addCleanup(close)
        return process

    def test_windows_terminal_control_is_not_a_linux_command(self):
        command = [sys.executable, "-IB", str(SOURCE / "client.py")]
        help_text = subprocess.run(command + ["--help"], capture_output=True, timeout=5, check=True)
        self.assertIn(b"requires a separate serial-monitor-terminal share", b" ".join(help_text.stdout.split()))
        denied = subprocess.run(command + ["terminal", "list"], capture_output=True, timeout=5)
        self.assertNotEqual(0, denied.returncode)
        self.assertFalse(self.address.exists())

    def test_private_owner_single_listener_and_clean_restart(self):
        relay = self.start()
        self.assertEqual(relay.stdout.read(1), b"R")
        self.assertEqual(self.folder.stat().st_mode & 0o777, 0o700)
        self.assertEqual(self.launcher.stat().st_mode & 0o077, 0)
        self.assertEqual(self.start().communicate(timeout=5)[0], b"B")
        self.assertTrue(self.address.is_socket())
        with socket.socket(socket.AF_UNIX) as peer:
            peer.settimeout(5)
            peer.connect(str(self.address))
            self.assertEqual(peer.recv(1), b"R")
            self.assertEqual(relay.stdout.read(1), b"C")
            peer.sendall(b"one\ntwo\n")
            self.assertEqual(relay.stdout.read(12), struct.pack("!I", 8) + b"one\ntwo\n")
            relay.stdin.write(struct.pack("!I", 6) + b"reply\n")
            relay.stdin.flush()
            self.assertEqual(peer.recv(6, socket.MSG_WAITALL), b"reply\n")
        self.assertEqual(relay.stdout.read(4), bytes(4))
        # Preserve exclusivity between CLI calls and drain a late response.
        self.assertEqual(self.start().communicate(timeout=5)[0], b"B")
        relay.stdin.write(struct.pack("!I", 4) + b"late" + bytes(4))
        relay.stdin.flush()
        with socket.socket(socket.AF_UNIX) as peer:
            peer.settimeout(5)
            peer.connect(str(self.address))
            self.assertEqual(peer.recv(1), b"R")
            self.assertEqual(relay.stdout.read(1), b"C")
            relay.stdin.write(struct.pack("!I", 4) + b"next")
            relay.stdin.flush()
            self.assertEqual(peer.recv(4, socket.MSG_WAITALL), b"next")
        self.assertEqual(relay.stdout.read(4), bytes(4))
        relay.communicate(bytes(4), timeout=5)
        self.assertEqual(relay.returncode, 0)
        self.assertFalse(self.address.exists())
        another = self.start()
        self.assertEqual(another.stdout.read(1), b"R")
        another.communicate(timeout=5)
        self.assertFalse(self.address.exists())

    def test_preexisting_launcher_is_preserved_and_unpinned_tx_is_rejected(self):
        self.folder.mkdir(mode=0o700, parents=True)
        previous = self.folder / "client-v1.py"
        previous.write_text("original")
        relay = self.start()
        self.assertEqual(relay.stdout.read(1), b"R")
        self.assertEqual(previous.read_text(), "original")
        for args in [["request", "--text", "test"], ["capture"]]:
            result = subprocess.run([sys.executable, "-I", str(self.launcher), *args],
                                    env=self.env, timeout=5, capture_output=True)
            self.assertNotEqual(result.returncode, 0)
            self.assertIn(b"--target", result.stderr)
        self.assertEqual(relay.communicate(timeout=5)[0], b"")

    def test_upgrades_only_identified_original_launchers(self):
        self.folder.mkdir(mode=0o700, parents=True)
        old = b"identified previous version\n"
        self.launcher.write_bytes(old)
        self.launcher.chmod(0o600)
        digest = hashlib.sha256(old).hexdigest()
        scope = runpy.run_path(str(SOURCE / "relay.py"))
        self.assertIn("5a068a20998cf4a21482f781ecd4dad3715ddb8ce71914df701f18073f3ed0dd", scope["PREVIOUS_CLIENTS"])
        self.assertIn("0364d7779b865e7fa85fc9470d4ec13bbe2e84e1feb0b914231909ed664a5c88", scope["PREVIOUS_CLIENTS"])
        self.assertIn("1261560a6bf09f22ed10b5cfbb543c6bab4c5f4794240c8fc0b28f087f72dd1b", scope["PREVIOUS_CLIENTS"])
        scope["PREVIOUS_CLIENTS"].add(digest)
        previous = Path.cwd()
        try:
            os.chdir(self.folder)
            scope["install_client"](b"replacement")
            self.assertEqual(self.launcher.read_bytes(), b"replacement")
            self.launcher.write_bytes(b"user edits")
            with self.assertRaises(PermissionError):
                scope["install_client"](b"replacement")
            self.assertEqual(self.launcher.read_bytes(), b"user edits")
        finally:
            os.chdir(previous)

    def test_stalled_reader_does_not_keep_the_share_locked(self):
        relay = self.start()
        self.assertEqual(relay.stdout.read(1), b"R")
        with socket.socket(socket.AF_UNIX) as peer:
            peer.settimeout(5)
            peer.connect(str(self.address))
            self.assertEqual(peer.recv(1), b"R")
            self.assertEqual(relay.stdout.read(1), b"C")
            # The peer stays attached but never reads the output. Closing SSH
            # must interrupt the wait and release the private directory lock.
            frame = struct.pack("!I", 32768) + bytes(32768)
            out, _ = relay.communicate(frame * 96, timeout=12)
            self.assertEqual(out, bytes(4))
        self.assertFalse(self.address.exists())

    def test_untrusted_directory_and_unknown_files_are_not_overwritten(self):
        self.folder.mkdir(parents=True)
        self.folder.chmod(0o755)
        self.assertEqual(self.start().communicate(timeout=5)[0], b"P")
        self.folder.chmod(0o700)
        self.launcher.write_text("unrelated")
        self.assertEqual(self.start().communicate(timeout=5)[0], b"P")
        self.assertEqual(self.launcher.read_text(), "unrelated")
        self.assertFalse(self.address.exists())


if __name__ == "__main__":
    unittest.main()

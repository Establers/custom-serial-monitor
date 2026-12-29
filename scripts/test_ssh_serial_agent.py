"""Linux-only offline checks for the two embedded SSH helpers (no SSH login or COM)."""
import os
from pathlib import Path
import socket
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
        self.launcher = self.folder / "client-v1.py"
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
            self.assertEqual(relay.stdout.read(8), b"one\ntwo\n")
            relay.stdin.write(b"reply\n")
            relay.stdin.flush()
            self.assertEqual(peer.recv(6, socket.MSG_WAITALL), b"reply\n")
        self.assertEqual(relay.wait(timeout=5), 0)
        self.assertFalse(self.address.exists())
        another = self.start()
        self.assertEqual(another.stdout.read(1), b"R")
        another.communicate(timeout=5)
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

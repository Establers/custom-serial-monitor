"""No network by default. Set SERIAL_MONITOR_TEST_PYTHON_DOWNLOAD=1 to verify a real download."""
import os
from pathlib import Path
import select
import shutil
import subprocess
import sys
import tempfile
import unittest

LAUNCHER = Path(__file__).resolve().parents[1] / "plugins/serial-monitor/scripts/linux-python.sh"


@unittest.skipUnless(sys.platform.startswith("linux"), "Linux runtime provisioning")
class RuntimeTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.home = Path(tmp.name)
        self.tools = self.home / "tools"
        self.tools.mkdir()
        self.runtime = self.home / ".cache/serial-monitor-runtime"
        for name in ("env", "uname", "id", "stat", "mkdir", "mktemp", "rm", "sha256sum", "tar", "gzip",
                     "mv", "ldd", "grep", "cat", "sed", "awk", "head", "tr", "cut", "readlink"):
            if shutil.which(name):
                (self.tools / name).symlink_to(shutil.which(name))
        self.env = dict(os.environ, HOME=str(self.home), PATH=str(self.tools))
        self.assertIsNone(shutil.which("python3", path=self.env["PATH"]))

    def launch(self, role="serial-monitor-relay", timeout=10):
        return subprocess.run(["/bin/sh", "-c", LAUNCHER.read_text(), role, "-I", "-u", "-c",
                               "import sys; print(sys.version.split()[0]); print(sys.stdin.readline().strip())"],
                              env=self.env, cwd=self.home, capture_output=True, timeout=timeout, input=b"payload\n")

    def test_system_python_never_touches_cache(self):
        (self.tools / "python3").symlink_to(sys.executable)
        result = self.launch()
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(result.stdout, (sys.version.split()[0] + "\npayload\n").encode())
        self.assertFalse(self.runtime.parent.exists())

    def test_bad_checksum_cannot_publish_or_run(self):
        curl = self.tools / "curl"
        curl.write_text('#!/bin/sh\nwhile [ "$1" != -o ]; do shift; done\nprintf corrupt > "$2"\n')
        curl.chmod(0o700)
        result = self.launch()
        self.assertNotEqual(result.returncode, 0)
        self.assertEqual(result.stdout, b"D")
        self.assertIn(b"checksum mismatch", result.stderr)
        self.assertEqual(list(self.runtime.iterdir()), [])
        result = self.launch("serial-monitor-install")
        self.assertNotEqual(result.returncode, 0)
        self.assertEqual(result.stdout, b"")

    def test_unsafe_cache_and_unknown_installations_are_preserved(self):
        self.runtime.parent.mkdir()
        other = self.home / "user files"
        other.mkdir()
        self.runtime.symlink_to(other, target_is_directory=True)
        self.assertNotEqual(self.launch().returncode, 0)
        self.assertEqual(list(other.iterdir()), [])
        self.runtime.unlink()
        self.runtime.mkdir(mode=0o700)
        existing = self.runtime / "python"
        existing.write_text("mine")
        self.assertNotEqual(self.launch().returncode, 0)
        self.assertEqual(existing.read_text(), "mine")

    @unittest.skipUnless(os.getenv("SERIAL_MONITOR_TEST_PYTHON_DOWNLOAD") == "1", "Opt-in release download")
    def test_first_download_and_offline_reuse(self):
        curl = self.tools / "curl"
        curl.symlink_to(shutil.which("curl"))
        result = self.launch(timeout=180)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(result.stdout, b"D3.15.3\npayload\n")
        curl.unlink()
        cached = self.launch()
        self.assertEqual(cached.returncode, 0, cached.stderr)
        self.assertEqual(cached.stdout, b"3.15.3\npayload\n")
        self.assertFalse((self.home / ".profile").exists())
        # Verify the copied CLI command with no global interpreter.
        agent = LAUNCHER.parents[3] / "SerialMonitor.Ssh/Agent"
        relay = "CLIENT_SOURCE = " + repr((agent / "client.py").read_bytes()) + "\n" + (agent / "relay.py").read_text()
        with subprocess.Popen(["/bin/sh", str(LAUNCHER), "-I", "-u", "-c", relay],
                              stdin=subprocess.PIPE, stdout=subprocess.PIPE, env=self.env) as proc:
            try:
                self.assertTrue(select.select([proc.stdout], [], [], 10)[0])
                self.assertEqual(proc.stdout.read(1), b"R")
                command = 'env PATH="$PATH:$HOME/.cache/serial-monitor-runtime/python/bin" python3 -I "$HOME/.cache/serial-monitor-ssh/client-v2.py" --help'
                cli = subprocess.run(["/bin/sh", "-c", command], env=self.env, capture_output=True, timeout=10)
                self.assertEqual(cli.returncode, 0, cli.stderr)
                self.assertIn(b"status", cli.stdout)
            finally:
                proc.stdin.close()
                proc.wait(timeout=5)


if __name__ == "__main__":
    unittest.main()

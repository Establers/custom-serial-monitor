"""Offline regression tests for the soak verdict. Never open a port."""
from contextlib import redirect_stdout
import io
import json
from pathlib import Path
from tempfile import TemporaryDirectory
import unittest

from audit import audit, packet


class AuditTests(unittest.TestCase):
    def setUp(self):
        temp = TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.folder = Path(temp.name)
        self.rows, self.wire, self.raw = [], [], bytearray()
        sent = requests = 0

        def sample(state, at, batch):
            self.rows.append(dict(
                state=state, at=f"2026-12-30T00:00:{at:02d}+00:00", elapsed=batch * 10, seconds=20,
                runId="run", mode="idle", generation=int(at > 0), engine="candidate", port="COM3",
                pid=10, baud=115200, nativeIdleMs=40, Batches=batch, Frames=batch, Groups=requests,
                EarlyIdleMarks=0, ReceivedChunkCount=requests, WrittenByteCount=sent, raw=len(self.raw),
                ReceivedByteCount=len(self.raw), SerialFrameErrorCount=0, SerialOverrunErrorCount=0,
                SerialLineErrorBoundarySuppressionCount=0, SerialParityErrorCount=0, ConnectionErrorCount=0,
                error=None, LastError=None))

        def add(label, reply, payload=None):
            nonlocal sent, requests
            tx = payload or (label + "\r\n").encode()
            sent += len(tx)
            requests += 1
            self.wire.append(dict(request=requests, label=label, offset=len(self.raw), tx=tx.hex()))
            if isinstance(reply, str):
                self.wire.append(dict(request=requests, reply=reply))
                reply = (reply + "\r\n").encode()
            self.raw.extend(reply)

        def status(n):
            # Exercise wrap at 2**32 milliseconds.
            tick = (2**32 - 4000 + n * 10000) % 2**32
            add("STATUS?", f"STATUS tick={tick} baud=115200 commands={5+n*3} parse_errors=0 rx_drops=0 "
                           f"uart_errors=0 tx_rejected=0 records={n} injected_drop=0 injected_dup=0 injected_crc=0")

        sample("starting", 0, 0)
        add("ID?", "ID NUCLEO-F103RB STM32F103RB SERIAL-LAB/1")
        add("BUILD?", "BUILD version=1.8.0 protocol=1 id=5412A7E884FBF935")
        add("SELFTEST", "SELFTEST PASS crc=PASS fixtures=PASS limits=PASS build=5412A7E884FBF935")
        add("MONITOR?", "MONITOR enabled=0 heartbeat_ms=1000")
        status(0)
        sample("identified", 1, 0)
        for n in (1, 2):
            add("HEX 1", b"OK HEX count=1\r\n" + packet(0x90, 1, 32))
            add(f"ECHO {n}", packet(0x82, n, 1024), packet(2, n, 1024))
            status(n)
            sample("running", 1 + n * 10, n)
        add("RTU", "OK RTU")
        sample("passed", 22, 2)

    def verify(self, **options):
        for name, data in (("progress", self.rows), ("wire", self.wire)):
            (self.folder / f"{name}.jsonl").write_text("".join(json.dumps(x) + "\n" for x in data), encoding="utf-8")
        (self.folder / "rx.bin").write_bytes(self.raw)
        with redirect_stdout(io.StringIO()):
            audit(self.folder, **options)

    def test_finished_and_running_are_distinct(self):
        self.verify(seconds=20, run_id="run", mode="idle")
        self.rows.pop()
        self.verify(prefix=True)
        with self.assertRaises(ValueError):
            self.verify()

    def test_identity_timing_and_counters(self):
        for option in (dict(seconds=86400), dict(run_id="other"), dict(mode="immediate")):
            with self.subTest(option=option), self.assertRaises(ValueError):
                self.verify(**option)
        for index, key, value in ((2, "runId", "other"), (3, "generation", 2), (2, "engine", "changed"),
                                  (3, "elapsed", 19), (4, "elapsed", 86400), (2, "Groups", None),
                                  (2, "at", "2026-12-30T00:00:00+00:00"), (4, "at", "2026-12-30T00:01:10+00:00"),
                                  (2, "WrittenByteCount", 1), (3, "SerialOverrunErrorCount", 1)):
            old = self.rows[index][key]
            self.rows[index][key] = value
            with self.subTest(key=key, value=value), self.assertRaises(ValueError):
                self.verify()
            self.rows[index][key] = old
        self.rows.pop(2)
        with self.assertRaisesRegex(ValueError, "batch"):
            self.verify()

    def test_missing_rejection(self):
        for row in self.rows:
            row.update(mode="rollback", nativeIdleMs=0, Groups=None)
        with self.assertRaisesRegex(ValueError, "rejection"):
            self.verify()

    def test_status_tick_and_raw_integrity(self):
        self.raw[-15] ^= 1
        with self.assertRaisesRegex(ValueError, "RX mismatch"):
            self.verify()
        self.raw[-15] ^= 1
        for event in self.wire:
            if "tick=6000 " in event.get("reply", ""):
                event["reply"] = event["reply"].replace("tick=6000 ", "tick=9000 ")
        self.raw = self.raw.replace(b"tick=6000 ", b"tick=9000 ")
        with self.assertRaisesRegex(ValueError, "MCU tick"):
            self.verify()


if __name__ == "__main__":
    unittest.main()

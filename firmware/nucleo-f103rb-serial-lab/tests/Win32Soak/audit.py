"""Recheck a Win32Soak evidence directory without opening a serial port."""
import argparse
import binascii
import json
import re
import struct
from datetime import datetime
from pathlib import Path

MODES = ("immediate", "idle", "rollback", "rates")


def require(ok, message):
    if not ok:
        raise ValueError(message)


def packet(kind, seq, size):
    payload = bytes((seq + i) & 255 for i in range(size))
    body = struct.pack("<BIH", kind, seq, size) + payload
    return b"\xa5\x5a" + body + struct.pack("<H", binascii.crc_hqx(body, 0xffff))


def checkpoints(path, prefix, seconds, run_id, mode):
    # Freeze the readable prefix before opening the wire log. A live writer
    # might already be appending the next (not yet committed) observation.
    with path.open("rb") as progress:
        end = path.stat().st_size
        first = previous = origin = None
        while progress.tell() < end:
            line = progress.readline(end - progress.tell())
            if not line.endswith(b"\n"):
                require(prefix and previous and previous["state"] == "running", "Truncated checkpoint")
                break
            row = json.loads(line)
            stamp = datetime.fromisoformat(row["at"])
            require(stamp.tzinfo is not None, "Missing clock offset")
            row["utc"] = stamp.timestamp()
            state = row["state"]
            if first is None:
                first = row
                require(state == "starting" and 1 <= row["seconds"] <= 259200, "Invalid start")
                require(seconds is None or seconds == row["seconds"], "Wrong target duration")
                require(row["runId"] and (run_id is None or run_id == row["runId"]), "Wrong run ID")
                mode = row.get("mode", mode)
                require(mode in MODES, "Specify --mode for older logs")
                require(row["nativeIdleMs"] == (40 if mode in ("idle", "rates") else 0), "Wrong receive mode")
            else:
                for key in ("seconds", "runId", "pid", "port", "engine", "nativeIdleMs", "baud"):
                    require(row[key] == first[key], f"Changed {key}")
                require(row.get("mode") == first.get("mode"), "Changed mode")
                require(0 <= row["utc"] - previous["utc"] <= 45, "Wall-clock gap or reversal")
                require(0 <= row["elapsed"] - previous["elapsed"] <= 45, "Elapsed time discontinuity")
                require(row["generation"] > 0 and row["ReceivedChunkCount"] > previous["ReceivedChunkCount"],
                        "Missing RX or invalid session")
                if previous["state"] == "starting":
                    require(state == "identified" and row["Batches"] == row["elapsed"] == 0, "Missing identification")
                else:
                    require(previous["state"] != "passed" and row["generation"] == previous["generation"], "Changed session")
                    require(state in ("running", "passed"), "Failed or stopped run")
                    require(row["Batches"] == previous["Batches"] + int(state == "running"), "Missing or repeated batch")
                    require(row.get("RateChecks", 0) == (8 if mode == "rates" else 0), "Wrong baud check count")
                    if state == "running":
                        require(row["elapsed"] > previous["elapsed"], "No elapsed traffic time")
                        if origin is None:
                            require(row["elapsed"] <= row["utc"] - previous["utc"] + 1, "Late first sample")
                            origin = row["utc"] - row["elapsed"]
                        require(abs(row["utc"] - origin - row["elapsed"]) <= 2, "Host clock disagreement")
                    else:
                        require(previous["state"] == "running" and previous["elapsed"] >= row["seconds"],
                                "Target duration not covered by verified batches")
            require(not row["error"] and not row["LastError"], "Reported failure")
            for key in ("SerialOverrunErrorCount", "SerialFrameErrorCount", "SerialParityErrorCount",
                        "SerialLineErrorBoundarySuppressionCount", "ConnectionErrorCount"):
                require(row[key] == 0, key)
            previous = row
            yield row


def audit(folder, prefix=False, seconds=None, run_id=None, mode=None):
    rows = checkpoints(folder / "progress.jsonl", prefix, seconds, run_id, mode)
    first = next(rows)
    require(mode is None or mode == first.get("mode", mode), "Wrong test mode")
    mode = first.get("mode", mode)
    identified = next(rows)

    # HEX always restarts at 1. Reuse an independently encoded 176 KiB
    # reference instead of retaining the stream or recalculating it per batch.
    reference = b"".join(packet(0x90, seq, 32) for seq in range(1, 4097))
    with (folder / "wire.jsonl").open(encoding="utf-8") as log, (folder / "rx.bin").open("rb") as rx:
        events = (json.loads(line) for line in log)
        sent = requests = frames = 0

        def request(label, tx=None):
            nonlocal sent, requests
            item = next(events)
            requests += 1
            require(item["request"] == requests and item["offset"] == rx.tell(), f"Offset at request {requests}")
            if label is None:
                label = item["label"]
                require(re.fullmatch(r"HEX [0-9]{1,4}", label), "Invalid HEX request")
            expected = tx if tx is not None else (label + "\r\n").encode("ascii")
            require(item["label"] == label and bytes.fromhex(item["tx"]) == expected, f"TX {requests}")
            sent += len(expected)
            return label

        def expect(data):
            offset = rx.tell()
            require(rx.read(len(data)) == data, f"RX mismatch in request {requests} starting at {offset}")

        def query(label):
            request(label)
            result = next(events)
            require(result["request"] == requests, "Reply out of order")
            expect((result["reply"] + "\r\n").encode("ascii"))
            return result["reply"]

        def status():
            line = query("STATUS?")
            require(line.startswith("STATUS "), "Missing status")
            values = {k: int(v) for k, v in (entry.split("=") for entry in line.split()[1:])}
            require(values["baud"] == 115200 and not any(values[key] for key in
                    ("parse_errors", "rx_drops", "uart_errors", "tx_rejected", "injected_drop",
                     "injected_dup", "injected_crc")), "Device errors")
            return values

        def burst():
            count = int(request(None).split()[1])
            require(1 <= count <= 4096, "Batch size")
            expect(f"OK HEX count={count}\r\n".encode("ascii"))
            expect(reference[:count * 43])
            return count

        def compare(row):
            require(sent == row["WrittenByteCount"] and frames == row["Frames"], "TX or frame count")
            require(rx.tell() == row["raw"] == row["ReceivedByteCount"], "RX byte count")
            if mode in ("idle", "rates"):
                require(row.get("Groups") == requests and row["EarlyIdleMarks"] == 0, "HEX log group count")

        require(query("ID?") == "ID NUCLEO-F103RB STM32F103RB SERIAL-LAB/1", "Board ID")
        build = re.fullmatch(r"BUILD version=1\.\d+\.\d+ protocol=1 id=([A-F0-9]{16})", query("BUILD?"))
        require(build, "Build ID")
        require(query("SELFTEST") == "SELFTEST PASS crc=PASS fixtures=PASS limits=PASS build=" + build[1], "Self-test")
        require(query("MONITOR?").startswith("MONITOR enabled=0 "), "Monitor active")
        initial = status()
        compare(identified)
        if mode == "rollback":
            rejection = next(events).get("rejected", "")
            require("previous settings were restored" in rejection and "XON/XOFF 0x11/0x13" in rejection
                    and "XON/XOFF 0x00/0x00" in rejection, "No verified XON/XOFF rejection")
        if mode == "rates":
            for rate in (9600, 19200, 38400, 57600, 230400, 460800, 921600, 115200):
                require(query(f"BAUD {rate}") == f"OK BAUD {rate} SWITCH_IN_MS=500", "Baud acknowledgement")
                request(f"READY {rate}", b"")
                expect(f"READY BAUD {rate}\r\n".encode("ascii"))
                require(query(f"PING baud-{rate}") == f"PONG baud-{rate}", "Baud probe")
                require(burst() == 20, "Baud probe length")
                frames += 20
            checked = status()
            require((checked["records"] - initial["records"]) % 2**32 == frames, "Baud records")
            require((checked["commands"] - initial["commands"]) % 2**32 == 25, "Baud commands")
        previous_tick, last = initial["tick"], identified
        for row in rows:
            if row["state"] == "passed":
                require(query("RTU") == "OK RTU", "RTU restore")
                compare(row)
                last = row
                continue
            batch = row["Batches"]
            frames += burst()
            request(f"ECHO {batch}", packet(2, batch, 1024))
            expect(packet(0x82, batch, 1024))
            current = status()
            require((current["records"] - initial["records"]) % 2**32 == frames, "Device record count")
            commands = batch * 3 + (25 if mode == "rates" else 0)
            require((current["commands"] - initial["commands"]) % 2**32 == commands, "Device command count")
            # The MCU has a wrapping millisecond clock. Check each interval
            # as well as the whole run, allowing 1% relative clock drift.
            step = (current["tick"] - previous_tick) % 2**32 / 1000
            total = (current["tick"] - initial["tick"]) % 2**32 / 1000
            require(0 < step and abs(step - (row["utc"] - last["utc"])) <= 2, "MCU tick discontinuity")
            require(abs(total - (row["utc"] - identified["utc"])) <= 2 + total * 0.01, "MCU clock drift")
            previous_tick, last = current["tick"], row
            compare(row)
        complete = last["state"] == "passed"
        require(complete or prefix and last["state"] == "running", "No completed run or verified prefix")
        if complete:
            require(not rx.read(1) and next(events, None) is None, "Extra evidence after RTU")
        print(f"{'PASS' if complete else 'PREFIX ONLY'} {folder.name}  {frames} frames  {requests} requests  RX {rx.tell()}  TX {sent}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directory", type=Path)
    parser.add_argument("--prefix", action="store_true", help="check through the last completed batch of a live run")
    parser.add_argument("--seconds", type=int, help="expected test duration")
    parser.add_argument("--run-id", help="expected runId recorded when starting the test")
    parser.add_argument("--mode", choices=MODES, help="expected mode (required for evidence without a mode field)")
    args = parser.parse_args()
    audit(args.directory, args.prefix, args.seconds, args.run_id, args.mode)

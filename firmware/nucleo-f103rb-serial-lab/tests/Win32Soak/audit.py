"""Recheck a Win32Soak evidence directory without opening a serial port."""
import argparse
import binascii
import json
import re
import struct
from pathlib import Path


def require(ok, message):
    if not ok:
        raise ValueError(message)


def packet(kind, seq, size):
    payload = bytes((seq + i) & 255 for i in range(size))
    body = struct.pack("<BIH", kind, seq, size) + payload
    return b"\xa5\x5a" + body + struct.pack("<H", binascii.crc_hqx(body, 0xffff))


def audit(folder, prefix):
    with (folder / "progress.jsonl").open(encoding="utf-8") as progress:
        last = None
        for line in progress:
            if line.endswith("\n"):
                last = json.loads(line)
    require(last and last["state"] in (("running", "passed") if prefix else ("passed",)),
            "A complete run is required unless --prefix is used on a running test.")
    complete = last["state"] == "passed"
    if complete:
        require(last["elapsed"] >= last["seconds"], "Early end")
    require(last["Batches"] > 0 and not last["error"] and not last["LastError"], "Failed or empty run")
    for key in ("SerialOverrunErrorCount", "SerialFrameErrorCount", "SerialParityErrorCount",
                "SerialLineErrorBoundarySuppressionCount", "ConnectionErrorCount"):
        require(last[key] == 0, key)

    # HEX always restarts at 1. Reuse an independently encoded 176 KiB
    # reference instead of retaining the stream or recalculating it per batch.
    reference = b"".join(packet(0x90, seq, 32) for seq in range(1, 4097))
    with (folder / "wire.jsonl").open(encoding="utf-8") as log, (folder / "rx.bin").open("rb") as rx:
        events = (json.loads(line) for line in log)
        sent = requests = frames = 0

        def request(label, tx=None):
            nonlocal sent, requests
            item = next(events)
            if "rejected" in item and requests == 5:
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

        require(query("ID?") == "ID NUCLEO-F103RB STM32F103RB SERIAL-LAB/1", "Board ID")
        build = re.fullmatch(r"BUILD version=1\.\d+\.\d+ protocol=1 id=([A-F0-9]{16})", query("BUILD?"))
        require(build, "Build ID")
        require(query("SELFTEST") == "SELFTEST PASS crc=PASS fixtures=PASS limits=PASS build=" + build[1], "Self-test")
        require(query("MONITOR?").startswith("MONITOR enabled=0 "), "Monitor active")
        def burst():
            count = int(request(None).split()[1])
            require(1 <= count <= 4096, "Batch size")
            expect(f"OK HEX count={count}\r\n".encode("ascii"))
            expect(reference[:count * 43])
            return count

        initial = status()
        if last.get("RateChecks"):
            require(last["RateChecks"] == 8, "Incomplete baud changes")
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
        for batch in range(1, last["Batches"] + 1):
            frames += burst()
            request(f"ECHO {batch}", packet(2, batch, 1024))
            expect(packet(0x82, batch, 1024))
            current = status()
            require((current["records"] - initial["records"]) % 2**32 == frames, "Device record count")
            commands = batch * 3 + (25 if last.get("RateChecks") else 0)
            require((current["commands"] - initial["commands"]) % 2**32 == commands, "Device command count")
        if complete:
            require(query("RTU") == "OK RTU", "RTU restore")
            require(not rx.read(1) and next(events, None) is None, "Extra evidence after RTU")
        require(sent == last["WrittenByteCount"] and frames == last["Frames"], "TX or frame count")
        require(rx.tell() == last["raw"] == last["ReceivedByteCount"], "RX byte count")
        if last.get("Groups") is not None:
            require(last["Groups"] == requests, "HEX log group count")
        print(f"{'PASS' if complete else 'PREFIX ONLY'} {folder.name}  {frames} frames  {requests} requests  RX {rx.tell()}  TX {sent}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directory", type=Path)
    parser.add_argument("--prefix", action="store_true", help="check through the last completed batch of a live run")
    args = parser.parse_args()
    audit(args.directory, args.prefix)

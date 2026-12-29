"""Serial Monitor SSH client. Python 3 standard library, Linux only."""
import argparse
import json
import os
from pathlib import Path
import select
import socket
import struct
import sys
import time
import uuid


def connect():
    os.chdir(Path(__file__).resolve().parent)
    end = time.monotonic() + 3
    while True:
        sock = socket.socket(socket.AF_UNIX)
        sock.settimeout(3)
        try:
            sock.connect("control.sock")
            _, uid, _ = struct.unpack("3i", sock.getsockopt(socket.SOL_SOCKET, socket.SO_PEERCRED, 12))
            if uid != os.getuid():
                raise PermissionError("Unexpected socket owner")
            if sock.recv(1) == b"R":
                sock.settimeout(None)
                return sock
        except (FileNotFoundError, ConnectionRefusedError, ConnectionResetError):
            pass
        sock.close()
        # Admission only. Never reconnect or replay after accepting a request.
        if time.monotonic() >= end:
            raise SystemExit("Serial Monitor is offline or busy. Start serial sharing in Plugin or SSH. One client at a time.")
        time.sleep(0.1)


def stdio(sock):
    while True:
        ready, _, _ = select.select([0, sock], [], [])
        if sock in ready:
            data = sock.recv(32768)
            if not data:
                return
            sys.stdout.buffer.write(data)
            sys.stdout.buffer.flush()
        if 0 in ready:
            data = os.read(0, 32768)
            if not data:
                return
            sock.sendall(data)


def call(sock, name, args, target):
    sock.settimeout(95)
    stream = sock.makefile("rb")

    def rpc(method, params, message_id=None):
        obj = dict(jsonrpc="2.0", method=method, params=params)
        if message_id is not None:
            obj["id"] = message_id
        sock.sendall(json.dumps(obj).encode() + b"\n")
        if message_id is not None:
            line = stream.readline(4 * 1024 * 1024)
            if not line.endswith(b"\n"):
                raise SystemExit("Incomplete response. Check captures by request ID before any further TX.")
            response = json.loads(line)
            if response.get("id") != message_id or "error" in response:
                raise SystemExit(str(response.get("error", "Unexpected reply")))
            return response["result"]

    rpc("initialize", dict(protocolVersion="2025-06-18", capabilities={},
        clientInfo=dict(name="serial-monitor-linux", version="2")), 1)
    rpc("notifications/initialized", {})
    # Check the caller's original tab and generation on this socket. A reconnect
    # to the same port or a new share must never silently retarget a command.
    info = rpc("tools/call", dict(name="serial_get_status", arguments={}), 2)["structuredContent"]
    if not info["success"]:
        print(json.dumps(info, ensure_ascii=False))
        return 1
    state = info["data"]
    current = state["instanceId"] + ":" + str(state["sessionGeneration"])
    if target is not None and target != current:
        raise SystemExit("The shared connection changed. Check status and copy a new prompt. No command sent.")
    if name == "serial_get_status":
        state["target"] = current
        print(json.dumps(info, ensure_ascii=False))
        return 0
    args["instanceId"] = state["instanceId"]
    if name in ("serial_capture_rx", "serial_send_and_capture"):
        args.update(port=state["port"], sessionGeneration=state["sessionGeneration"], requestId=uuid.uuid4().hex)
        print("requestId=" + args["requestId"], file=sys.stderr, flush=True)
    result = rpc("tools/call", dict(name=name, arguments=args), 3)
    print(json.dumps(result["structuredContent"], ensure_ascii=False))
    return int(result.get("isError", False))


def main():
    parser = argparse.ArgumentParser(description="Control the serial port shared with this Linux account.", allow_abbrev=False)
    parser.add_argument("--target", help="Copy data.target from status. Required for request and capture.")
    sub = parser.add_subparsers(dest="action")
    sub.add_parser("mcp")
    sub.add_parser("status")
    captures = sub.add_parser("captures")
    captures.add_argument("--request-id")
    captures.add_argument("--offset", type=int, default=0)
    read = sub.add_parser("read")
    read.add_argument("--capture-id", required=True)
    read.add_argument("--offset", type=int, default=0)
    read.add_argument("--format", choices=["text", "hex"])
    for verb in ("request", "capture"):
        command = sub.add_parser(verb)
        command.add_argument("--duration-ms", type=int, default=2000)
        if verb == "request":
            payload = command.add_mutually_exclusive_group(required=True)
            payload.add_argument("--text")
            payload.add_argument("--hex")
            command.add_argument("--ending", choices=["crlf", "cr", "lf", "none"], default="crlf")
    opts = parser.parse_args()
    if opts.action in ("request", "capture") and not opts.target:
        parser.error("Specify --target before the verb, using data.target from status.")
    if opts.action in (None, "mcp") and opts.target is not None:
        parser.error("MCP supplies instanceId and sessionGeneration in each capture request.")
    with connect() as sock:
        if opts.action in (None, "mcp"):
            return stdio(sock)
        if opts.action == "status":
            return call(sock, "serial_get_status", {}, opts.target)
        if opts.action == "captures":
            args = dict(offset=opts.offset)
            if opts.request_id:
                args["requestId"] = opts.request_id
            return call(sock, "serial_list_captures", args, opts.target)
        if opts.action == "read":
            args = dict(captureId=opts.capture_id, offset=opts.offset)
            if opts.format:
                args["format"] = opts.format
            return call(sock, "serial_read_capture", args, opts.target)
        args = dict(durationMs=opts.duration_ms)
        if opts.action == "capture":
            return call(sock, "serial_capture_rx", args, opts.target)
        if opts.hex is not None:
            args.update(txMode="hex", command=opts.hex, format="hex")
        else:
            args.update(txMode="text", command=opts.text, lineEnding=opts.ending)
        return call(sock, "serial_send_and_capture", args, opts.target)


if __name__ == "__main__":
    try:
        sys.exit(main())
    except OSError as error:
        sys.exit("Serial Monitor SSH: " + str(error) + ". Do not retry uncertain TX.")

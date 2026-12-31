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


RESERVATION_TOOLS = {"serial_reserve", "serial_release", "serial_reservation_status"}
LIBRARY_TOOLS = {"serial_list_commands", "serial_command_apply", "serial_command_run",
                 "serial_rule_list", "serial_rule_apply", "serial_event_stats"}
CAPTURE_TOOLS = {"serial_send_and_capture", "serial_capture_rx", "serial_command_run",
                 "serial_send", "serial_modbus_read", "serial_modbus_write"}
DISCOVERY_TOOLS = {"serial_get_capabilities", "serial_list_instances", "serial_doctor",
                   "serial_modbus_build", "serial_modbus_decode"}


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
            if globals().get("TERMINAL_ONLY"):
                raise SystemExit("Terminal offline or busy. Check SSH sharing in the Windows terminal tab. One client at a time.")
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
        wire = json.dumps(obj, ensure_ascii=False, separators=(",", ":"), allow_nan=False).encode()
        if len(wire) > 128 * 1024:
            raise SystemExit("Request exceeds 128 KiB. Split the batch.")
        sock.sendall(wire + b"\n")
        if message_id is not None:
            line = stream.readline(4 * 1024 * 1024)
            if not line.endswith(b"\n"):
                if globals().get("TERMINAL_ONLY"):
                    raise SystemExit("Incomplete terminal response. Read the current screen. Do not repeat input.")
                raise SystemExit("Incomplete response. Check captures by request ID before any further TX.")
            response = json.loads(line)
            if response.get("id") != message_id or "error" in response:
                raise SystemExit(str(response.get("error", "Unexpected reply")))
            return response["result"]

    rpc("initialize", dict(protocolVersion="2025-06-18", capabilities={},
        clientInfo=dict(name="serial-monitor-linux", version="2")), 1)
    rpc("notifications/initialized", {})
    if (name in DISCOVERY_TOOLS or name.startswith("serial_terminal_")) and target is None:
        result = rpc("tools/call", dict(name=name, arguments=args), 2)
        print(json.dumps(result["structuredContent"], ensure_ascii=False))
        return int(result.get("isError", False))
    # Check the caller's original tab and generation on this socket. A reconnect
    # to the same port or a new share must never silently retarget a command.
    info = rpc("tools/call", dict(name="serial_get_status", arguments={}), 2)["structuredContent"]
    if not info["success"]:
        print(json.dumps(info, ensure_ascii=False))
        return 1
    state = info["data"]
    current = state["instanceId"] + ":" + str(state["sessionGeneration"])
    if not state["connected"]:
        current += ":offline"
    if target is not None and target != current:
        raise SystemExit("The shared connection changed. Check status and copy a new prompt. No command sent.")
    if name == "serial_get_status":
        state["target"] = current
        print(json.dumps(info, ensure_ascii=False))
        return 0
    if name not in DISCOVERY_TOOLS:
        args["instanceId"] = state["instanceId"]
    pinned = state.get("fullControl") and name not in DISCOVERY_TOOLS and name != "serial_list_ports"
    if pinned or name in LIBRARY_TOOLS or name in CAPTURE_TOOLS:
        if not target:
            raise SystemExit("Supply --target from status.")
        explicit_port = name == "serial_connect" or name in RESERVATION_TOOLS
        if not state["connected"] and not explicit_port:
            raise SystemExit("The shared tab is disconnected. Check status and connect explicitly.")
        if not explicit_port and args.get("port", state["port"]) != state["port"]:
            raise SystemExit("The selected port differs from the shared connection.")
        args.setdefault("port", state["port"])
        args["sessionGeneration"] = state["sessionGeneration"]
    if name in CAPTURE_TOOLS:
        args.setdefault("requestId", uuid.uuid4().hex)
        print("requestId=" + args["requestId"], file=sys.stderr, flush=True)
    destination = args.pop("out", None)
    result = rpc("tools/call", dict(name=name, arguments=args), 3)
    if destination is not None and result["structuredContent"]["success"]:
        with destination.open("x", encoding="utf-8") as file:
            json.dump(result["structuredContent"]["data"], file, ensure_ascii=False, indent=2)
    print(json.dumps(result["structuredContent"], ensure_ascii=False))
    return int(result.get("isError", False))


class Parser(argparse.ArgumentParser):
    def __init__(self, *args, **kwargs):
        super().__init__(*args, allow_abbrev=False, argument_default=argparse.SUPPRESS, **kwargs)


def unique_object(pairs):
    result = {}
    for name, value in pairs:
        if name in result:
            raise ValueError("Duplicate JSON field: " + name)
        result[name] = value
    return result


def read_file(path, limit):
    # Resolve Linux files before connect() enters the private socket directory.
    with open(path, "rb") as source:
        data = source.read(limit + 1)
    if not data or len(data) > limit:
        raise ValueError("Invalid or oversized file")
    return data.decode("utf-8-sig")


def flag(value):
    if value not in ("true", "false"):
        raise argparse.ArgumentTypeError("Use true or false.")
    return value == "true"


def page(parser):
    parser.add_argument("--offset", type=int)
    parser.add_argument("--limit", type=int)


def identify(parser):
    target = parser.add_mutually_exclusive_group(required=True)
    target.add_argument("--name")
    target.add_argument("--id")


def capture_options(parser):
    parser.add_argument("--duration-ms", dest="durationMs", type=int, default=2000)
    parser.add_argument("--preview-bytes", dest="previewBytes", type=int)
    parser.add_argument("--format", choices=("text", "hex"))
    parser.add_argument("--request-id", dest="requestId")


def payload_options(parser, required):
    payload = parser.add_mutually_exclusive_group(required=required)
    for key in ("text", "text-file", "hex"):
        payload.add_argument("--" + key)
    parser.add_argument("--ending", dest="lineEnding")


def library_options(sub, kind, list_tool, edit_tool):
    verbs = sub.add_parser(kind).add_subparsers(dest="verb")
    listing = verbs.add_parser("list")
    listing.set_defaults(tool=list_tool)
    listing.add_argument("--mode", choices=("terminal", "hex"))
    listing.add_argument("--name")
    listing.add_argument("--id")
    listing.add_argument("--revision")
    page(listing)
    if kind == "quick":
        listing.description = ("Interactive commands have requiresInput=true, an empty command and a display-only "
                               "template. Enter values in the Windows app. Never send the template.")
        listing.add_argument("--group")
        run = verbs.add_parser("run", description="Run a reviewed fixed command. Commands marked requiresInput in quick list need interactive entry in the Windows app.")
        run.set_defaults(tool="serial_command_run")
        identify(run)
        run.add_argument("--revision", required=True)
        capture_options(run)
    else:
        listing.add_argument("--enabled", type=flag)
        test = verbs.add_parser("test")
        test.set_defaults(tool=list_tool)
        test.add_argument("--mode", choices=("terminal", "hex"), required=True)
        test.add_argument("--sample", required=True)
        test.add_argument("--direction", choices=("rx", "tx"))
        for key in ("id", "name", "revision"):
            test.add_argument("--" + key)
        page(test)
    edits = ["add", "update", "delete", "apply"]
    if kind == "rule":
        edits += ["enable", "disable"]
    for verb in edits:
        edit = verbs.add_parser(verb)
        edit.set_defaults(tool=edit_tool)
        edit.add_argument("--revision")
        edit.add_argument("--dry-run", action="store_true", dest="dryRun")
        if verb == "apply":
            edit.add_argument("--file", required=True)
            continue
        if verb == "add":
            edit.add_argument("--name", required=kind == "quick")
        else:
            identify(edit)
        if verb not in ("add", "update"):
            continue
        if verb == "update":
            edit.add_argument("--rename")
        if kind == "quick":
            payload_options(edit, verb == "add")
            edit.add_argument("--shortcut")
            edit.add_argument("--group")
        else:
            edit.add_argument("--mode", choices=("terminal", "hex"), required=verb == "add")
            edit.add_argument("--keyword", required=verb == "add")
            edit.add_argument("--direction", choices=("rx", "tx", "both"))
            edit.add_argument("--foreground")
            edit.add_argument("--background")
            edit.add_argument("--trigger-sequence", dest="triggerSequence")
            edit.add_argument("--priority", type=int)
            edit.add_argument("--cooldown-seconds", dest="cooldownSeconds", type=int)
            edit.add_argument("--case-sensitive", dest="caseSensitive", type=flag)
            for key in ("enabled", "regex", "event", "highlight", "filter", "tray", "sound", "popup"):
                edit.add_argument("--" + key, type=flag)


def full_control_options(sub):
    for verb, tool in (("reserve", "serial_reserve"), ("reservation", "serial_reservation_status"),
                       ("release", "serial_release")):
        cmd = sub.add_parser(verb)
        cmd.set_defaults(tool=tool)
        cmd.add_argument("--port", required=True)
        if verb == "reserve":
            cmd.add_argument("--ttl-seconds", type=int, dest="ttlSeconds")
            cmd.add_argument("--wait-ms", type=int, dest="waitMs")
            cmd.add_argument("--also", type=lambda ports: [p.strip() for p in ports.split(",")], dest="additionalPorts")
    sub.add_parser("ports").set_defaults(tool="serial_list_ports")
    opening = sub.add_parser("connect")
    opening.set_defaults(tool="serial_connect")
    opening.add_argument("--port", required=True)
    opening.add_argument("--baud", dest="baudRate", type=int, required=True)
    sub.add_parser("disconnect").set_defaults(tool="serial_disconnect")
    mode = sub.add_parser("mode")
    mode.set_defaults(tool="serial_get_status")
    mode.add_argument("--set", dest="mode", choices=("terminal", "hex"))
    settings = sub.add_parser("configure")
    settings.set_defaults(tool="serial_configure")
    settings.add_argument("--baud", dest="baudRate", type=int)
    settings.add_argument("--byte-timeout-ms", dest="byteTimeoutMs", type=int)
    settings.add_argument("--data-bits", dest="dataBits", type=int)
    settings.add_argument("--stop-bits", dest="stopBits")
    settings.add_argument("--parity")
    settings.add_argument("--handshake")
    lines = sub.add_parser("lines")
    lines.set_defaults(tool="serial_get_control_lines")
    change = lines.add_mutually_exclusive_group()
    for line in ("dtr", "rts", "rts-toggle"):
        change.add_argument("--" + line, choices=("on", "off"))
    send = sub.add_parser("send")
    send.set_defaults(tool="serial_send")
    payload_options(send, True)
    send.add_argument("--request-id", dest="requestId")
    send.add_argument("--format", choices=("text", "hex"))
    send.add_argument("--preview-bytes", dest="previewBytes", type=int)
    live = sub.add_parser("live")
    live.set_defaults(tool="serial_read_live")
    live.add_argument("--capture-id", "--capture", dest="captureId", required=True)
    live.add_argument("--format", choices=("text", "hex"))
    page(live)
    cancel = sub.add_parser("cancel")
    cancel.set_defaults(tool="serial_cancel_capture")
    cancel.add_argument("--request-id", dest="requestId", required=True)
    report = sub.add_parser("export")
    report.set_defaults(tool="serial_export_report")
    choice = report.add_mutually_exclusive_group(required=True)
    choice.add_argument("--capture", dest="captureId")
    choice.add_argument("--run", dest="runId")
    report.add_argument("--out", type=Path)
    sequences = sub.add_parser("sequence").add_subparsers(dest="verb")
    for verb in ("list", "get", "save", "delete", "run", "status", "cancel"):
        cmd = sequences.add_parser(verb)
        cmd.set_defaults(tool="serial_sequence_" + ("start" if verb == "run" else verb))
        if verb == "list":
            page(cmd)
        elif verb == "save":
            cmd.add_argument("--file", required=True)
            cmd.add_argument("--overwrite", type=flag)
        elif verb in ("status", "cancel"):
            cmd.add_argument("--run", dest="runId", required=verb == "cancel")
        else:
            cmd.add_argument("--name", required=True)
    modbus = sub.add_parser("modbus").add_subparsers(dest="verb")
    for verb in ("build", "decode", "read", "write"):
        cmd = modbus.add_parser(verb)
        cmd.set_defaults(tool="serial_modbus_" + verb)
        if verb != "build":
            cmd.add_argument("--local-echo", dest="localEcho", type=flag)
        if verb == "decode":
            cmd.add_argument("--request-hex", dest="requestHex", required=True)
            cmd.add_argument("--response-hex", dest="responseHex", required=True)
            continue
        cmd.add_argument("--unit", dest="unitId", type=int, required=True)
        cmd.add_argument("--function", type=int, required=True)
        cmd.add_argument("--address", type=int, required=True)
        values = cmd.add_mutually_exclusive_group(required=True)
        if verb != "write":
            values.add_argument("--quantity", type=int)
        if verb != "read":
            values.add_argument("--value", type=int)
            values.add_argument("--values", type=lambda text: [int(v) for v in text.split(",")])
        if verb == "write":
            cmd.add_argument("--confirm", type=flag, required=True)
        if verb != "build":
            cmd.add_argument("--duration-ms", dest="durationMs", type=int)
            cmd.add_argument("--request-id", dest="requestId")


def parse_terminal():
    parser = Parser(description="Use the one Windows terminal explicitly shared with this Linux account. "
                    "Run terminal list, then terminal read. Check canInput and revision before input. Never replay uncertain input.")
    sub = parser.add_subparsers(dest="action")
    sub.add_parser("mcp")
    sub.add_parser("describe").set_defaults(tool="serial_get_capabilities")
    terminal = sub.add_parser("terminal")
    verbs = terminal.add_subparsers(dest="verb")
    verbs.add_parser("list").set_defaults(tool="serial_terminal_list")
    read = verbs.add_parser("read")
    read.set_defaults(tool="serial_terminal_read")
    read.add_argument("--terminal", dest="terminalId", required=True)
    read.add_argument("--after")
    read.add_argument("--wait-ms", dest="waitMs", type=int)
    send = verbs.add_parser("input")
    send.set_defaults(tool="serial_terminal_input")
    send.add_argument("--terminal", dest="terminalId", required=True)
    send.add_argument("--revision", required=True)
    send.add_argument("--request-id", dest="requestId", required=True)
    payload = send.add_mutually_exclusive_group(required=True)
    payload.add_argument("--text")
    payload.add_argument("--key")
    send.add_argument("--enter", action="store_true")
    flags = [a.split("=", 1)[0] for a in sys.argv[1:] if a.startswith("--")]
    if len(flags) != len(set(flags)):
        parser.error("Duplicate terminal option.")
    args = vars(parser.parse_args())
    action = args.pop("action", None)
    args.pop("verb", None)
    if action in (None, "mcp"):
        return None, {}, None
    if "tool" not in args or ("enter" in args and "text" not in args):
        parser.error("Choose terminal list|read|input. Only --text accepts --enter.")
    return args.pop("tool"), args, None


def parse():
    if globals().get("TERMINAL_ONLY"):
        return parse_terminal()
    parser = Parser(description="Control the serial port shared with this Linux account. "
                    "Windows terminal control requires a separate serial-monitor-terminal share.")
    parser.add_argument("--reservation-id", dest="reservationId", help="ID from reserve for changes, capture, TX, renewal or release.")
    parser.add_argument("--target", help="Pin data.target from status before the verb.")
    sub = parser.add_subparsers(dest="action")
    sub.add_parser("mcp")
    full_control_options(sub)
    sub.add_parser("status").set_defaults(tool="serial_get_status")
    sub.add_parser("instances").set_defaults(tool="serial_list_instances")
    sub.add_parser("doctor").set_defaults(tool="serial_doctor")
    describe = sub.add_parser("describe")
    describe.set_defaults(tool="serial_get_capabilities")
    describe.add_argument("--summary", action="store_true")
    captures = sub.add_parser("captures")
    captures.set_defaults(tool="serial_list_captures")
    captures.add_argument("--request-id", dest="requestId")
    page(captures)
    read = sub.add_parser("read")
    read.set_defaults(tool="serial_read_capture")
    read.add_argument("--capture-id", dest="captureId", required=True)
    read.add_argument("--format", choices=("text", "hex"))
    page(read)
    capture = sub.add_parser("capture")
    capture.set_defaults(tool="serial_capture_rx")
    capture_options(capture)
    request = sub.add_parser("request")
    request.set_defaults(tool="serial_send_and_capture")
    capture_options(request)
    payload_options(request, True)
    library_options(sub, "quick", "serial_list_commands", "serial_command_apply")
    library_options(sub, "rule", "serial_rule_list", "serial_rule_apply")
    events = sub.add_parser("events")
    events.set_defaults(tool="serial_event_stats")
    events.add_argument("verb", nargs="?", choices=("stats",), default="stats")
    events.add_argument("--name")
    events.add_argument("--mode", choices=("terminal", "hex"))
    events.add_argument("--port")
    events.add_argument("--snapshot", dest="snapshotId")
    events.add_argument("--last-minutes", dest="lastMinutes", type=int)
    page(events)

    argv = sys.argv[1:]
    flags = [a.split("=", 1)[0] for a in argv if a.startswith("--")]
    if len(flags) != len(set(flags)):
        parser.error("Duplicate option. Use --text=VALUE for literal command flags.")
    # Accept the same option before or after the verb, including grouped commands.
    reservation = []
    if "--reservation-id" in flags:
        start = next(i for i, a in enumerate(argv) if a.split("=", 1)[0] == "--reservation-id")
        end = start + (1 if "=" in argv[start] else 2)
        reservation = argv[start:end]
        if len(reservation) == 1 and "=" not in reservation[0] or len(reservation) == 2 and reservation[1].startswith("--"):
            parser.error("--reservation-id requires an ID.")
        del argv[start:end]
    index = 2 if argv[:1] == ["--target"] else int(bool(argv and argv[0].startswith("--target=")))
    if argv[index:index+1] == ["commands"]:
        argv[index:index+1] = ["quick", "list"]
    if argv[index:index+1] == ["rules"]:
        argv[index] = "rule"
        if len(argv) == index + 1 or argv[index+1].startswith("--"):
            argv.insert(index + 1, "list")
    args = vars(parser.parse_args(reservation + argv))
    reservation_id = args.pop("reservationId", None)
    target = args.pop("target", None)
    action = args.pop("action", None)
    if action in (None, "mcp"):
        if target is not None or reservation_id is not None:
            parser.error("Use instanceId, port and sessionGeneration on the individual MCP calls.")
        return None, {}, None
    tool = args.pop("tool", None)
    verb = args.pop("verb", None)
    if not tool:
        parser.error("Choose a subcommand. See " + action + " --help.")
    if action == "mode" and "mode" in args:
        tool = "serial_set_mode"
    if action == "lines" and args:
        line, setting = args.popitem()
        args.update(line=line, enabled=setting == "on")
        tool = "serial_set_control_line"
    if tool not in DISCOVERY_TOOLS | {"serial_get_status", "serial_list_captures", "serial_read_capture"} and not target:
        parser.error("Specify --target before the verb, using data.target from status.")
    if tool == "serial_sequence_save":
        args["sequence"] = json.loads(read_file(args.pop("file"), 48 * 1024), object_pairs_hook=unique_object)
        if not isinstance(args["sequence"], dict):
            parser.error("Use one sequence definition object.")
    if "out" in args:
        args["out"] = args["out"].absolute()
    if "text_file" in args:
        args["text"] = read_file(args.pop("text_file"), 65539)
    if "text" in args:
        args.update(command=args.pop("text"), txMode="text")
        if action in ("request", "send"):
            args.setdefault("lineEnding", "crlf")
    if "hex" in args:
        if args.get("lineEnding", "none") != "none":
            parser.error("HEX does not append a line ending.")
        args.update(command=args.pop("hex"), txMode="hex")
        if action in ("request", "send"):
            args.setdefault("format", "hex")
    if tool in ("serial_rule_apply", "serial_command_apply"):
        envelope = {key: args.pop(key) for key in ("revision", "dryRun") if key in args}
        if verb == "apply":
            changes = json.loads(read_file(args["file"], 96 * 1024), object_pairs_hook=unique_object)
            if not isinstance(changes, list) or not 1 <= len(changes) <= 200:
                parser.error("Use a JSON array of 1..200 changes.")
        else:
            if verb in ("enable", "disable"):
                args["enabled"] = verb == "enable"
                verb = "update"
            changes = [dict(op=verb, **args)]
        args = dict(changes=changes, **envelope)
    if reservation_id is not None:
        if tool in DISCOVERY_TOOLS or tool == "serial_get_status":
            parser.error("Use --reservation-id on a device operation.")
        args["reservationId"] = reservation_id
    return tool, args, target


def main():
    tool, args, target = parse()
    with connect() as sock:
        if tool is None:
            return stdio(sock)
        return call(sock, tool, args, target)


if __name__ == "__main__":
    try:
        sys.exit(main())
    except (OSError, ValueError, RecursionError) as error:
        if globals().get("TERMINAL_ONLY"):
            sys.exit("Terminal connection failed. Read the current screen. Do not repeat input. " + str(error))
        sys.exit("Serial Monitor SSH: " + str(error) + ". Do not retry uncertain TX.")

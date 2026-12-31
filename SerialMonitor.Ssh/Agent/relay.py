"""One SSH channel and private Unix listener for the lifetime of a share."""
import fcntl
import hashlib
import os
from pathlib import Path
import select
import socket
import stat
import struct
import sys
import tempfile


# Only unmodified clients shipped with earlier builds can be upgraded in place.
# Keep the v2 path stable for existing MCP registrations and editor prompts.
PREVIOUS_CLIENTS = {
    "419ceabea4b4da0ca661efbbb939bf6ffaa3e92b1e80b8a0d0cb406042bf33ff",  # before terminal-specific recovery guidance
    "46f8e70e1935bbfbb99d4a0668a01ea2c54fae5e17f6b7b8283047cce1ec6225",  # corresponding terminal client
    "5a068a20998cf4a21482f781ecd4dad3715ddb8ce71914df701f18073f3ed0dd",  # before independent terminal shares
    "0364d7779b865e7fa85fc9470d4ec13bbe2e84e1feb0b914231909ed664a5c88",  # before terminal scope notice
    "fa2e4521be1de305632348f43c168cd3727893a0f8134fab88ddcaea2d188ac1",  # before safe template listing
    "97af3ce792ef4c4387c7336f9d0f1c5ba1c46760db20bf2c3dd83dcf41234e47",  # before interactive quick command help
    "272e9bed652148ed92cba2d1a443edccc109af9d82f074f6bd629bb778f17067",  # before device reservations
    "1261560a6bf09f22ed10b5cfbb543c6bab4c5f4794240c8fc0b28f087f72dd1b",
}


def private_directory():
    os.umask(0o077)
    cache = Path.home() / ".cache"
    cache.mkdir(mode=0o700, exist_ok=True)
    folder = cache / ("serial-monitor-terminal" if globals().get("TERMINAL_ONLY") else "serial-monitor-ssh")
    folder.mkdir(mode=0o700, exist_ok=True)
    entry = folder.lstat()
    if not stat.S_ISDIR(entry.st_mode) or entry.st_uid != os.getuid() or entry.st_mode & 0o077:
        raise PermissionError("private directory required")
    os.chdir(folder)
    lock = os.open(".", os.O_RDONLY | os.O_DIRECTORY)
    fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
    return lock


def install_client(source):
    path = Path("client-v2.py")
    def read_owned():
        info = path.lstat()
        if (not stat.S_ISREG(info.st_mode) or info.st_uid != os.getuid()
                or info.st_nlink != 1 or info.st_size > 65536 or info.st_mode & 0o022):
            raise PermissionError("unrecognized launcher")
        return path.read_bytes()

    old = read_owned() if os.path.lexists(path) else None
    if old == source:
        return
    if old is not None and hashlib.sha256(old).hexdigest() not in PREVIOUS_CLIENTS:
        raise PermissionError("unrecognized launcher")
    with tempfile.TemporaryDirectory(dir=".", prefix=".install-") as work:
        pending = Path(work) / "client"
        pending.write_bytes(source)
        if old is None:
            os.link(pending, path)
        else:
            if read_owned() != old:
                raise PermissionError("launcher changed")
            os.replace(pending, path)


def read_exact(size):
    data = bytearray()
    while len(data) < size:
        if not select.select([0], [], [], 10)[0]:
            raise EOFError()
        part = os.read(0, size - len(data))
        if not part:
            raise EOFError()
        data.extend(part)
    return data


def frame():
    size, = struct.unpack("!I", read_exact(4))
    if size > 32768:
        raise EOFError()
    return read_exact(size)


def write(data):
    sys.stdout.buffer.write(data)
    sys.stdout.buffer.flush()


def session(peer, server):
    _, uid, _ = struct.unpack("3i", peer.getsockopt(socket.SOL_SOCKET, socket.SO_PEERCRED, 12))
    if uid != os.getuid():
        return
    peer.settimeout(5)
    try:
        peer.sendall(b"R")
    except OSError:
        return
    write(b"C")
    while True:
        ready, _, _ = select.select([0, peer, server], [], [])
        if server in ready:
            server.accept()[0].close()  # Do not queue another agent behind this one.
        if 0 in ready:
            reply = frame()
            if not reply:
                raise EOFError()
            try:
                peer.sendall(reply)
            except OSError:
                break
        if peer in ready:
            try:
                data = peer.recv(32768)
            except OSError:
                break
            if not data:
                break
            write(struct.pack("!I", len(data)) + data)
    # Two-way EOF barrier. Drain late replies meant for the departing peer
    # before admitting another client, without releasing the account lock.
    write(bytes(4))
    while frame():
        pass


def serve(source):
    lock = private_directory()
    install_client(source)
    address = Path("control.sock")
    if address.is_socket() and not address.is_symlink():
        address.unlink()  # Stale socket after a killed session; we hold the directory lock.
    with socket.socket(socket.AF_UNIX) as server:
        server.bind(str(address))
        try:
            server.listen(1)
            write(b"R")
            while True:
                ready, _, _ = select.select([0, server], [], [])
                if 0 in ready:
                    return
                with server.accept()[0] as peer:
                    session(peer, server)
        finally:
            address.unlink()
            os.close(lock)


if __name__ == "__main__":
    try:
        serve(CLIENT_SOURCE)
    except BlockingIOError:
        os.write(1, b"B")
        sys.exit(2)
    except PermissionError:
        os.write(1, b"P")
        sys.exit(3)
    except (EOFError, BrokenPipeError, ConnectionResetError):
        pass

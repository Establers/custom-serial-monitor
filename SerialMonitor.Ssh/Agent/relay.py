"""One SSH channel and private Unix listener for the lifetime of a share."""
import fcntl
import os
from pathlib import Path
import select
import socket
import stat
import struct
import sys


def private_directory():
    os.umask(0o077)
    cache = Path.home() / ".cache"
    cache.mkdir(mode=0o700, exist_ok=True)
    folder = cache / "serial-monitor-ssh"
    folder.mkdir(mode=0o700, exist_ok=True)
    entry = folder.lstat()
    if not stat.S_ISDIR(entry.st_mode) or entry.st_uid != os.getuid() or entry.st_mode & 0o077:
        raise PermissionError("private directory required")
    os.chdir(folder)
    lock = os.open(".", os.O_RDONLY | os.O_DIRECTORY)
    fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
    return lock


def install_client(source):
    # Keep older, already registered MCP launchers intact.
    path = Path("client-v2.py")
    if path.is_symlink():
        raise PermissionError()
    try:
        with path.open("xb") as out:
            out.write(source)
    except FileExistsError:
        info = path.lstat()
        if (not stat.S_ISREG(info.st_mode) or info.st_uid != os.getuid()
                or info.st_size != len(source) or path.read_bytes() != source):
            raise PermissionError("unrecognized launcher")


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

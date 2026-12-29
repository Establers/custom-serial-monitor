"""One SSH exec channel per stdio client. No TCP listener and no shell input."""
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
    path = Path("client-v1.py")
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
            sys.stdout.buffer.write(b"R")
            sys.stdout.buffer.flush()
            ready, _, _ = select.select([0, server], [], [])
            if 0 in ready:
                return
            with server.accept()[0] as peer:
                _, uid, _ = struct.unpack("3i", peer.getsockopt(socket.SOL_SOCKET, socket.SO_PEERCRED, 12))
                if uid != os.getuid():
                    raise PermissionError()
                server.close()
                peer.sendall(b"R")
                sys.stdout.buffer.write(b"C")
                sys.stdout.buffer.flush()
                while True:
                    readable, _, _ = select.select([0, peer], [], [])
                    if 0 in readable:
                        chunk = os.read(0, 32768)
                        if not chunk:
                            return
                        peer.sendall(chunk)
                    if peer in readable:
                        chunk = peer.recv(32768)
                        if not chunk:
                            return
                        sys.stdout.buffer.write(chunk)
                        sys.stdout.buffer.flush()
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
except (BrokenPipeError, ConnectionResetError):
    pass

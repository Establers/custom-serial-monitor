"""Install the standalone SSH skill in the selected client's user directory."""
import fcntl
import hashlib
import json
import os
from pathlib import Path
import stat
import sys
import tempfile


# SHA-256 of distributed SKILL.md files, normalized to LF. Accept only
# known predecessors, never user edits or an unknown newer installation.
PREVIOUS = {
    "432650527fbb4ee23ac92eafa4f8e5c08f3b4ef80e7ba7fed99fdf9b50782741",  # before device reservations
    "7bd96d462c232511d3a5eea32a6dec42b19bc6f7c83db173e8a4611fc9890a1c",  # before bridge rule source metadata
    "f6abe9aa46b1aee4804bcb4043b549c6691253a8b88111d5014791f9d684706c",  # before shared libraries
    "0d124ca38dc7371b772197b2d5e2605458029f8f89f539aaf36133070b99f3d6",  # archive
    "e786dc1f4e6c08daff2c9d3076fb889845946aa06a58467cbeaa92ee3654ba11",  # 1989dfc
}
HOMES = {"agents": ".agents", "claude": ".claude"}


def checked_directory(path):
    path.mkdir(mode=0o700, exist_ok=True)
    info = path.lstat()
    if (not stat.S_ISDIR(info.st_mode) or info.st_uid != os.getuid()
            or info.st_mode & 0o022):
        raise PermissionError()


def read_owned(path):
    info = path.lstat()
    if (not stat.S_ISREG(info.st_mode) or info.st_uid != os.getuid()
            or info.st_size > 65536 or info.st_mode & 0o022 or info.st_nlink != 1):
        raise PermissionError()
    return path.read_bytes().replace(b"\r\n", b"\n")


def install(skill, ui, destination="agents"):
    agents = Path.home() / HOMES[destination]
    skills = agents / "skills"
    checked_directory(agents)
    checked_directory(skills)
    lock = os.open(skills, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW)
    try:
        fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        # Stage outside the managed directory so abrupt SSH termination cannot
        # leave an extra file that would block every future update. Prefer a
        # location outside discovery, but keep rename on the same filesystem.
        work = agents if agents.stat().st_dev == skills.stat().st_dev else skills
        target = skills / "serial-monitor-ssh"
        if os.path.lexists(target):
            checked_directory(target)
            if {p.name for p in target.iterdir()} != {"SKILL.md", "agents"}:
                return "conflict"
            checked_directory(target / "agents")
            if {p.name for p in (target / "agents").iterdir()} != {"openai.yaml"}:
                return "conflict"
            if read_owned(target / "agents" / "openai.yaml") != ui:
                return "conflict"
            path = target / "SKILL.md"
            old = read_owned(path)
            if old == skill:
                return "current"
            if hashlib.sha256(old).hexdigest() not in PREVIOUS:
                return "conflict"
            # Only SKILL.md changed in supported predecessors. Atomically
            # replace that one file after rechecking for concurrent edits.
            with tempfile.TemporaryDirectory(dir=work, prefix=".serial-monitor-ssh-") as scratch:
                pending = Path(scratch) / "pending"
                pending.write_bytes(skill)
                if read_owned(path) != old:
                    return "conflict"
                os.replace(pending, path)
            return "updated"

        # Publish the complete directory only after both writes succeeded.
        with tempfile.TemporaryDirectory(dir=work, prefix=".serial-monitor-ssh-") as scratch:
            staging = Path(scratch) / "serial-monitor-ssh"
            (staging / "agents").mkdir(parents=True)
            (staging / "agents" / "openai.yaml").write_bytes(ui)
            (staging / "SKILL.md").write_bytes(skill)
            if os.path.lexists(target):
                return "conflict"
            staging.rename(target)
        return "installed"
    finally:
        os.close(lock)


def main():
    os.umask(0o077)
    line = sys.stdin.buffer.readline(65537)
    if not line.endswith(b"\n") or len(line) > 65536:
        raise ValueError("Invalid skill payload")
    payload = json.loads(line)
    skill = payload["skill"].encode("utf-8")
    ui = payload["ui"].encode("utf-8")
    if not skill.startswith(b"---\nname: serial-monitor-ssh\n") or not ui.startswith(b"interface:"):
        raise ValueError("Unexpected skill")
    try:
        result = install(skill, ui, payload.get("destination", "agents"))
    except BlockingIOError:
        result = "busy"
    except (FileExistsError, PermissionError, NotADirectoryError):
        result = "unsafe"
    except OSError:
        result = "failed"
    print("serial-monitor-ssh:" + result, flush=True)


if __name__ == "__main__":
    main()

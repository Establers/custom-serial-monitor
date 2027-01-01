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
    "110610df3459da7ff2795bd9abe746790dc44fe9003a7e24f8c2c422211b6e2f",  # initial project note bundle
    "5bed938f1c31a74cbfb7d16749465a6f6f34266a8b5427953c7196d3d303e746",  # plugin 1.4.0
    "e2435f84cefe1b4d78ea3a55bed2f228e4bd7b487ecf6b90dcc48ec5b26bf9d6",  # before CLI-first workflows
    "55bbf918c933581d8bd4fa15cc120b2acef8dc77bd739b7fc6bbc24568b1f363",  # v1.10.0 before task guides
    "56175aab75149f3a80d20dcadb060815f0006f1c23fceafeffa9597b8ce831fe",  # before frame-specific approval guidance
    "97fcf81f7d660fe8d4f0d0c738d2033adcf34f693909323df31cc5d951de7fe1",  # before independent terminal shares
    "005b07b09305d3bf2673292bbdef8c90d20e55cd7006b2895beeaa7844aa4d45",  # before terminal scope notice
    "2dd3d47415d4faead5b7855e2825fc590dc25f21d91d1733682834361614ab7d",  # v1.9.3 before the compact prompt
    "bfa1f6ae040b2fe64153686d84a4fe3ce9fca376e0cd275aa5b313fc7c8ed364",  # before safe template listing
    "f3379376e3df0bceb30a0c06b6bcb3285888e256a96878226bc14dfe5f7fb36e",  # before interactive quick commands
    "46ce1ebe8651bc6e9161c22a008a923510a537c4d9300a6067e1925c773d1416",  # before follow-up lookup guidance
    "41bdc1298189546010cc951b59f2f5b5dd7d24cdeba57dce3032982cf19e055e",  # before user-scoped project notes
    "247f296441eb899d74c309a2a908ea29eb347bf46205460f3a43e1773d105585",  # before project onboarding
    "eb53b6b7fa1ce2d0bf96dfff536570388583505020fac58c3d7fa2b3ce354061",  # before firmware workflow
    "432650527fbb4ee23ac92eafa4f8e5c08f3b4ef80e7ba7fed99fdf9b50782741",  # before device reservations
    "7bd96d462c232511d3a5eea32a6dec42b19bc6f7c83db173e8a4611fc9890a1c",  # before bridge rule source metadata
    "f6abe9aa46b1aee4804bcb4043b549c6691253a8b88111d5014791f9d684706c",  # before shared libraries
    "0d124ca38dc7371b772197b2d5e2605458029f8f89f539aaf36133070b99f3d6",  # archive
    "e786dc1f4e6c08daff2c9d3076fb889845946aa06a58467cbeaa92ee3654ba11",  # 1989dfc
}
PREVIOUS_UI = {"a9c4e59c373ed8b5f361b1e7d7eceeab7f1ab0929f8d4fdbe5f358a53ee8a3fe"}
# Only these bundled files may be installed. Add released LF digests by file
# when changing a guide, just as for the main skill.
PREVIOUS_GUIDES = {
    "automation.md": set(),
    "firmware-notes.md": {
        "dcc4f7a2649a1062b69ae571586c7948b5c9bf9543d5e1f4eb60d7f404299016",
        "c2a1e24f118868e0bc46b05c52846c187de1fa57e63a33c1967a0c997f206faf",
    },
    "firmware.md": set(),
    "serial.md": {"cf3e3f60d2c43018f2398e8bfd6aa578a60f462a487c4ed9cd790dccff5fbde4"},
    "terminal.md": set(),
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


def stage_guides(root, guides):
    folder = root / "references"
    folder.mkdir()
    for name, content in guides.items():
        (folder / name).write_bytes(content)
    return folder


def install(skill, ui, guides, destination="agents"):
    if set(guides) != PREVIOUS_GUIDES.keys() or any(not data.startswith(b"# ") for data in guides.values()):
        raise ValueError("Unexpected skill references")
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
            names = {p.name for p in target.iterdir()}
            legacy = names == {"SKILL.md", "agents"}
            if not legacy and names != {"SKILL.md", "agents", "references"}:
                return "conflict"
            checked_directory(target / "agents")
            if {p.name for p in (target / "agents").iterdir()} != {"openai.yaml"}:
                return "conflict"
            files = [(target / "SKILL.md", skill, PREVIOUS),
                     (target / "agents" / "openai.yaml", ui, PREVIOUS_UI)]
            folder = target / "references"
            if not legacy:
                checked_directory(folder)
                if {p.name for p in folder.iterdir()} != guides.keys():
                    return "conflict"
                files = [(folder / name, content, PREVIOUS_GUIDES[name])
                         for name, content in guides.items()] + files
            # Validate all existing files before publishing any changes.
            originals = {path: read_owned(path) for path, _, _ in files}
            if legacy and hashlib.sha256(originals[target / "SKILL.md"]).hexdigest() not in PREVIOUS:
                return "conflict"
            changes = []
            for path, content, known in files:
                if originals[path] == content:
                    continue
                if hashlib.sha256(originals[path]).hexdigest() not in known:
                    return "conflict"
                changes.append((path, content))
            if not changes and not legacy:
                return "current"
            with tempfile.TemporaryDirectory(dir=work, prefix=".serial-monitor-ssh-") as scratch:
                for path, content in changes:
                    (Path(scratch) / path.name).write_bytes(content)
                # Publish all guides together before switching a legacy entry
                # point. An interrupted migration can resume with that layout.
                if legacy:
                    staged = stage_guides(Path(scratch), guides)
                    if os.path.lexists(folder) or any(read_owned(p) != old for p, old in originals.items()):
                        return "conflict"
                    staged.rename(folder)
                    originals.update({folder / name: data for name, data in guides.items()})
                for path, content in changes:
                    if any(read_owned(p) != old for p, old in originals.items()):
                        return "conflict"
                    os.replace(Path(scratch) / path.name, path)
                    originals[path] = content
            return "updated"

        # Publish the complete directory only after all writes succeeded.
        with tempfile.TemporaryDirectory(dir=work, prefix=".serial-monitor-ssh-") as scratch:
            staging = Path(scratch) / "serial-monitor-ssh"
            (staging / "agents").mkdir(parents=True)
            (staging / "agents" / "openai.yaml").write_bytes(ui)
            stage_guides(staging, guides)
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
    guides = {name: text.encode("utf-8") for name, text in payload["references"].items()}
    if not skill.startswith(b"---\nname: serial-monitor-ssh\n") or not ui.startswith(b"interface:"):
        raise ValueError("Unexpected skill")
    try:
        result = install(skill, ui, guides, payload.get("destination", "agents"))
    except BlockingIOError:
        result = "busy"
    except (FileExistsError, PermissionError, NotADirectoryError):
        result = "unsafe"
    except OSError:
        result = "failed"
    print("serial-monitor-ssh:" + result, flush=True)


if __name__ == "__main__":
    main()

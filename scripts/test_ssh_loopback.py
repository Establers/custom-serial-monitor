"""Run opt-in transport tests against an ephemeral SSH server. Requires asyncssh and bcrypt."""
import argparse
import asyncio
import json
import os
from pathlib import Path
import secrets
import shlex
import tempfile

import asyncssh


async def main(project, serial_rounds, native_commands, app, explorer, editor_sample, editor_mib):
    with tempfile.TemporaryDirectory() as temp:
        root = Path(temp)
        password = secrets.token_hex()
        user_key = asyncssh.generate_private_key('ssh-ed25519')
        rsa_key = asyncssh.generate_private_key('ssh-rsa', key_size=2048)
        rsa_path = root / 'id_rsa'
        rsa_key.write_private_key(rsa_path, passphrase=password)
        host_key = asyncssh.generate_private_key('ssh-ed25519')
        key_path = root / 'test_key'
        user_key.write_private_key(key_path, passphrase=password)
        files = root / 'files'
        files.mkdir()
        (files / 'logs').mkdir()
        if native_commands:
            (files / 'device.json').write_bytes(b'{}')

        class Files(asyncssh.SFTPServer):
            # A Windows filesystem cannot represent Unix rwx bits. Keep them
            # for the permission fixtures on this server, including READDIR.
            modes = {b'/device/startup.sh': 0o644, b'/permissions/special': 0o4644}
            published = None

            def with_mode(self, path, attrs):
                if path == self.published:
                    if path == b'/editor-publish/owner':
                        attrs.uid += 1
                    if path == b'/editor-publish/group':
                        attrs.gid += 1
                if path in self.modes or (os.name == 'nt' and path.startswith(b'/permissions/')):
                    mode = self.modes.get(path, 0o644)
                    attrs.permissions = (attrs.permissions & ~0o7777) | mode
                return attrs

            def lstat(self, path):
                return self.with_mode(path, asyncssh.SFTPAttrs.from_local(super().lstat(path)))

            def stat(self, path):
                return self.with_mode(path, asyncssh.SFTPAttrs.from_local(super().stat(path)))

            def setstat(self, path, attrs):
                if path == b'/permissions/ignored':
                    return
                if path in self.modes or (os.name == 'nt' and path.startswith(b'/permissions/')):
                    if attrs.permissions is None or attrs.size is not None:
                        raise asyncssh.SFTPFailure('Expected a permission-only change')
                    self.modes[path] = attrs.permissions & 0o7777
                    return
                return super().setstat(path, attrs)

            # Model a directory which can only be listed once. Individual
            # file metadata and reads remain available for verification.
            listed = False

            async def scandir(self, path):
                if path in (b'/bulk/from', b'/bulk/to'):
                    with (root / 'bulk-listings').open('ab') as log:
                        log.write(path + b'\n')
                if path == b'/nav-denied':
                    raise asyncssh.SFTPPermissionDenied('Directory listing denied')
                if path == b'/nav-cancel':
                    (root / 'nav-started').touch()
                    for _ in range(200):
                        if (root / 'nav-resume').exists():
                            break
                        await asyncio.sleep(0.02)
                if path == b'/single-list':
                    if self.listed:
                        raise asyncssh.SFTPPermissionDenied('Unexpected directory rescan')
                    self.listed = True
                async for entry in super().scandir(path):
                    self.with_mode(path.rstrip(b'/') + b'/' + entry.filename, entry.attrs)
                    yield entry

            async def wait_for_cancel(self, stage):
                (root / stage).touch()
                for _ in range(500):
                    if (root / (stage + '.release')).exists():
                        return
                    await asyncio.sleep(0.01)

            upload_opens = 0

            async def open(self, path, pflags, attrs):
                handle = super().open(path, pflags, attrs)
                if path.startswith(b'/parallel-cancel/.sm-') and path.endswith(b'.part'):
                    self.upload_opens += 1
                    if self.upload_opens == 2:
                        # The second file exists, but the client has no handle yet.
                        await self.wait_for_cancel('upload-opening')
                return handle

            async def posix_rename(self, oldpath, newpath):
                super().posix_rename(oldpath, newpath)
                self.published = newpath
                if newpath == b'/editor-publish/after':
                    await self.wait_for_cancel('after')
                elif newpath == b'/editor-publish/mode':
                    self.modes[newpath] = 0o4644
                elif newpath == b'/editor-publish/missing':
                    (files / 'editor-publish/missing').unlink()
                elif newpath == b'/editor-publish/reply':
                    raise asyncssh.SFTPFailure('Failed response after a completed rename')
                elif newpath == b'/editor-publish/changed':
                    (files / 'editor-publish/changed').write_bytes(b'BAD')
                elif newpath == b'/config/sensor.json':
                    if (root / 'remove-on-save').exists():
                        (files / 'config/sensor.json').unlink()
                    elif (root / 'hold-on-save').exists():
                        await self.wait_for_cancel('editor-ui')

            def rename(self, oldpath, newpath):
                # Another writer claims the second target after the preflight.
                if newpath == b'/collision/to/a.txt':
                    (files / 'collision/to/b.txt').write_bytes(b'late')
                return super().rename(oldpath, newpath)

            def realpath(self, path):
                # Model a final component replaced with a link, also on Windows.
                if path == b'/single-list/alias.txt':
                    return b'/single-list/tiny.txt'
                return super().realpath(path)

            slow_closes = 0

            async def read(self, file_obj, offset, size):
                data = super().read(file_obj, offset, size)
                if self.published == b'/editor-slow/device.txt' and data:
                    now = asyncio.get_running_loop().time()
                    if not hasattr(self, 'read_start'):
                        self.read_start = now
                    # Keep making progress at 1 MiB/s for more than five seconds.
                    await asyncio.sleep(max(0, self.read_start + (offset + len(data)) / 1048576 - now))
                return data

            async def close(self, file_obj):
                path = Path(os.fsdecode(file_obj.name))
                name = path.name
                super().close(file_obj)
                if path.parent == files / 'editor-before' and name.endswith('.part'):
                    await self.wait_for_cancel('before')
                if self.published == b'/editor-publish/timeout' and name == 'timeout':
                    await asyncio.sleep(12)
                if path.parent == files / 'editor-race' and name.endswith('.part'):
                    (path.parent / 'device.log').write_bytes(b'late writer')
                if name not in ('slow-copy.bin', 'slow-verify.bin', 'failed-verify.bin'):
                    return
                self.slow_closes += 1
                if self.slow_closes == (1 if name == 'slow-copy.bin' else 2):
                    if name == 'failed-verify.bin':
                        raise asyncssh.SFTPPermissionDenied('Verification close rejected')
                    # The bytes arrived, but the client has no CLOSE reply yet.
                    (root / (name + '.closing')).touch()
                    for _ in range(500):
                        if (root / (name + '.release')).exists():
                            break
                        await asyncio.sleep(0.02)

        class Server(asyncssh.SSHServer):
            def password_auth_supported(self):
                return True

            def public_key_auth_supported(self):
                return True

            def validate_password(self, username, value):
                return username == 'test' and value == password

            def validate_public_key(self, username, key):
                return username == 'test' and key in (user_key.convert_to_public(), rsa_key.convert_to_public())

        class SlowServer(Server):
            async def session_requested(self):
                (root / 'opening').touch()
                await asyncio.sleep(8)
                return asyncssh.SSHServerSession()

            def connection_lost(self, exc):
                if (root / 'opening').exists():
                    (root / 'disconnected').touch()

        async def echo(process):
            # Never execute commands from a test client.
            if process.command:
                repo = Path(__file__).resolve().parents[1]
                launcher = (repo / "plugins/serial-monitor/scripts/linux-python.sh").read_text(encoding="utf-8")
                args = shlex.split(process.command) if process.command.startswith("sh -c ") else []
                if not process.term_type and args[:4] == ["sh", "-c", launcher, "serial-monitor-install"]:
                    script = (repo / "SerialMonitor.Ssh/Agent/install_skill.py").read_text(encoding="utf-8")
                    skill = repo / "skills/serial-monitor-ssh"
                    expected = {"destination": "agents", "skill": (skill / "SKILL.md").read_text(encoding="utf-8"),
                                "ui": (skill / "agents/openai.yaml").read_text(encoding="utf-8"),
                                "references": {p.name: p.read_text(encoding="utf-8")
                                               for p in (skill / "references").glob("*.md")}}
                    if (args[4:] != ["-I", "-u", "-c", script]
                            or json.loads(await process.stdin.readline()) != expected):
                        process.exit(126)
                        return
                    marker = root / "skill-installed"
                    process.stdout.write(b"serial-monitor-ssh:current\n" if marker.exists() else b"serial-monitor-ssh:installed\n")
                    marker.touch()
                    process.exit(0)
                    return
                if (process.term_type or len(args) != 8 or
                        args[:7] != ["sh", "-c", launcher, "serial-monitor-relay", "-I", "-u", "-c"] or
                        not args[7].startswith("CLIENT_SOURCE = ")):
                    process.exit(126)
                    return
                # Simulate a standalone share waiting for the editor to attach.
                process.stdout.write(b'DR')
                try:
                    await process.stdin.read(1)
                except (asyncssh.SignalReceived, asyncssh.Error, ConnectionError):
                    pass
                return
            process.stdout.write(f'{process.term_type} {process.term_size[:2]}\n'.encode())
            while True:
                try:
                    data = await process.stdin.read(32768)
                except asyncssh.TerminalSizeChanged as change:
                    process.stdout.write(f'resize {change.width} {change.height}\n'.encode())
                    continue
                if not data or data == b'exit\r':
                    break
                if native_commands:
                    with (root / 'received.bin').open('ab') as output:
                        output.write(data)
                if data in (b'disconnect', b'abort'):
                    connection = process.channel.get_connection()
                    if data == b'abort':
                        connection.abort()
                    else:
                        connection.close()
                    return
                if data == b'pause-reader':
                    (root / 'reader-paused').touch()
                    # Stop advancing the receive window until the client disconnects.
                    await process.wait_closed()
                    return
                if data == b'final-output':
                    process.stdout.write(b'last line before exit\r\n')
                    break
                if data == b'flood':
                    process.stdout.write(b'x' * (2 * 1024 * 1024))
                else:
                    process.stdout.write(data)
            process.exit(0)

        async with await asyncssh.create_server(
            Server, '127.0.0.1', 0, server_host_keys=[host_key],
            encoding=None, line_editor=False, process_factory=echo,
            sftp_factory=lambda channel: Files(channel, chroot=str(files))
        ) as listener, await asyncssh.create_server(
            SlowServer, '127.0.0.1', 0, server_host_keys=[host_key]
        ) as slow:
            env = dict(os.environ, SM_TEST_SSH_PORT=str(listener.get_port()),
                       SM_TEST_SSH_SLOW_PORT=str(slow.get_port()),
                       SM_TEST_SSH_ROOT=str(root),
                       SM_TEST_SSH_PASSWORD=password, SM_TEST_SSH_KEY=str(key_path),
                       SM_TEST_SSH_RSA_KEY=str(rsa_path), SM_TEST_SSH_PIN=host_key.get_fingerprint(),
                       SM_TEST_SSH_SERIAL_ROUNDS=str(serial_rounds))
            if native_commands:
                env['SM_TEST_EDITOR_SAMPLE'] = editor_sample or ''
                env['SM_TEST_EDITOR_MIB'] = str(editor_mib or 1)
                env['SM_TEST_EDITOR_BOARD'] = str(Path(__file__).resolve().parents[1] / 'firmware' / 'nucleo-f103rb-serial-lab')
                command = ['pwsh', '-NoProfile', '-File', 'scripts/test_tabs_native.ps1',
                           '-AppPath', app, '-SshCommands', native_commands]
                if explorer:
                    command.append('-SftpExplorer')
            else:
                command = ['dotnet', 'test', project, '-c', 'Release', '--filter', 'FullyQualifiedName~.Ssh']
            test = await asyncio.create_subprocess_exec(*command, env=env,
                cwd=Path(__file__).resolve().parents[1])
            return await test.wait()


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('--project', default='SerialMonitor.Core.Tests')
    parser.add_argument('--native-commands', choices=('Before', 'After', 'Split', 'Retry'),
                        help='Check the WinUI SSH toolbar, split panes, or same-tab connection retries.')
    parser.add_argument('--app', type=Path, help='Built SerialMonitor.WinUI.exe for --native-commands.')
    parser.add_argument('--editor-sample', choices=('c', 'c-comments', 'c-color', 'log', 'ascii', 'workspace', 'layout'),
                        help='With --native-commands After, check a file, an eight-file workspace, or split/merge recovery.')
    parser.add_argument('--editor-mib', type=int, help='Exact log size in MiB (default 1). Does not override the editor limit.')
    parser.add_argument('--serial-rounds', type=int, default=1,
                        help='Repeat the WinUI mixed transfer test on one serial connection (1-100).')
    parser.add_argument('--explorer', action='store_true',
                        help='Drive the real mouse and File Explorer on an idle desktop with --native-commands After.')
    args = parser.parse_args()
    if args.editor_sample and (args.native_commands != 'After' or args.explorer):
        parser.error('--editor-sample requires --native-commands After without --explorer')
    if args.editor_mib is not None and (args.editor_sample not in ('ascii', 'log') or not 1 <= args.editor_mib <= 32):
        parser.error('--editor-mib requires a log or ascii sample and a size from 1 to 32')
    if args.explorer and args.native_commands != 'After':
        parser.error('--explorer requires --native-commands After')
    if not 1 <= args.serial_rounds <= 100:
        parser.error('--serial-rounds must be between 1 and 100')
    if bool(args.native_commands) != bool(args.app):
        parser.error('Provide --native-commands and --app together')
    raise SystemExit(asyncio.run(main(args.project, args.serial_rounds, args.native_commands,
                                      args.app.resolve() if args.app else None, args.explorer,
                                      args.editor_sample, args.editor_mib)))

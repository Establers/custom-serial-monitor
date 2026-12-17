// Loopback test fixture. No SSH command is passed to an operating system shell.
const { Server, utils } = require('ssh2');
const { createHash } = require('node:crypto');
const fs = require('node:fs');
const { spawn } = require('node:child_process');
const { shell, execute } = require('./shell.cjs');

const host = '127.0.0.1';
const report = err => {
  if (err.code !== 'ECONNRESET') console.error('SSH:', err.message);
};

function session(accept) {
  const session = accept();
  const pty = { term: 'no PTY', cols: 80, rows: 24 };
  let cancel;
  function resize(ok, reject, size) {
    if (size.term) pty.term = size.term.replace(/[^a-zA-Z0-9._+-]/g, '').slice(0, 48);
    if (size.cols) pty.cols = Math.min(size.cols, 4096);
    if (size.rows) pty.rows = Math.min(size.rows, 4096);
    ok?.();
  }
  session.on('error', report);
  session.on('pty', resize);
  session.on('window-change', resize);
  session.on('signal', (ok, reject, info) => {
    if (info.name === 'INT' && cancel) {
      cancel();
      ok?.();
    } else reject?.();
  });
  session.on('shell', ok => {
    const channel = ok();
    channel.on('error', report);
    cancel = shell(channel, pty);
  });
  session.on('exec', (ok, reject, info) => {
    const channel = ok();
    channel.on('error', report);
    execute(channel, pty, info.command).catch(report);
  });
}

function createServer(key) {
  // readline must edit the remote VT session even when this process has no TTY.
  if (process.env.TERM === 'dumb') process.env.TERM = 'xterm-256color';
  return new Server({ hostKeys: [key] }, client => {
    client.on('error', report);
    client.on('authentication', ctx => {
      if (ctx.method === 'password' && ctx.username === 'demo' && ctx.password === 'demo') ctx.accept();
      else ctx.reject(['password']);
    });
    client.on('ready', () => client.on('session', session));
  });
}

function start() {
  process.chdir(__dirname);
  const connect = process.argv.includes('--connect');
  const flag = process.argv.indexOf('--port');
  const port = flag < 0 ? 2222 : Number(process.argv[flag + 1]);
  if (!Number.isInteger(port) || port < 0 || port > 65535) throw new Error('Invalid --port');
  const keyFile = 'demo_host_key';
  if (!fs.existsSync(keyFile)) {
    fs.writeFileSync(keyFile, utils.generateKeyPairSync('ed25519').private, { flag: 'wx', mode: 0o600 });
  }
  const rawKey = fs.readFileSync(keyFile);
  const key = utils.parseKey(rawKey);
  if (key instanceof Error) throw key;
  const blob = key.getPublicSSH();
  const fingerprint = createHash('sha256').update(blob).digest('base64').replace(/=+$/, '');
  const server = createServer(rawKey);
  server.on('error', err => {
    if (err.code === 'EADDRINUSE' && connect && flag < 0) {
      console.log('Port 2222 is busy. Using a temporary local port.');
      return server.listen(0, host);
    }
    console.error(err.message);
    process.exit(1);
  });
  server.once('listening', () => {
    const bound = server.address().port;
    console.log('SSH demo | ' + host + ':' + bound + ' | user: demo | password: demo');
    console.log('Host key: SHA256:' + fingerprint);
    if (!connect) {
      console.log('Press Ctrl+C to stop.');
      return;
    }
    const hosts = 'demo_hosts.' + process.pid;
    fs.writeFileSync(hosts, '[' + host + ']:' + bound + ' ' + key.type + ' ' + blob.toString('base64') + '\n',
      { flag: 'wx' });
    process.once('exit', () => fs.rmSync(hosts, { force: true }));
    console.log('Password: demo (input hidden). Try demo, help or exit.\n');
    const ssh = spawn('ssh.exe', ['-F', 'NUL', '-o', 'UserKnownHostsFile=' + hosts,
      '-o', 'StrictHostKeyChecking=yes', '-o', 'PreferredAuthentications=password',
      '-p', String(bound), 'demo@' + host], { stdio: 'inherit' });
    ssh.once('error', err => { console.error(err.message); process.exit(1); });
    ssh.once('exit', code => process.exit(code ?? 1));
  });
  server.listen(port, host);
}

if (require.main === module) start();
module.exports = { createServer, host };

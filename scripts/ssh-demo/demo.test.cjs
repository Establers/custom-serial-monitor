const { test, before, after } = require('node:test');
const assert = require('node:assert/strict');
const { once } = require('node:events');
const { stripVTControlCharacters: plain } = require('node:util');
const { Client, utils } = require('ssh2');
const { createServer, host } = require('./server.cjs');

const key = utils.generateKeyPairSync('ed25519').private;
const server = createServer(key);
const prompt = 'device> ';

before(async () => {
  assert.equal(host, '127.0.0.1');
  server.listen(0, host);
  await once(server, 'listening');
});
after(() => server.close());

async function connect(t, password = 'demo') {
  const client = new Client();
  t.after(() => client.end());
  client.connect({
    host, port: server.address().port, username: 'demo', password,
    hostVerifier: data => data.equals(utils.parseKey(key).getPublicSSH())
  });
  await once(client, 'ready');
  return client;
}

async function open(t) {
  const client = await connect(t);
  const channel = await new Promise((resolve, reject) =>
    client.shell({ term: 'xterm-256color', cols: 80, rows: 24 },
      (err, stream) => err ? reject(err) : resolve(stream)));
  channel.setEncoding('utf8');
  let output = '';
  channel.on('data', chunk => { output += chunk; });
  async function send(keys, until = prompt) {
    const start = output.length;
    if (keys) channel.write(keys);
    const signal = AbortSignal.timeout(12000);
    while (!output.includes(until, start)) {
      try { await once(channel, 'data', { signal }); }
      catch (err) { throw new Error('Waiting for ' + until + ' in ' + JSON.stringify(output.slice(-180)), { cause: err }); }
    }
    return output.slice(start);
  }
  await send('');
  return { channel, send };
}

test('rejects the wrong password', async t => {
  await assert.rejects(connect(t, 'incorrect'), /authentication methods failed/);
});

test('tour, color codes, reset, Unicode and byte-by-byte writes', async t => {
  const { send } = await open(t);
  const tour = await send('demo\r');
  assert.match(tour, /100%/);
  assert.match(tour, /ERROR/);
  assert.match(tour, /한글폭/);
  const colors = await send('colors\r');
  for (const base of [30, 40, 90, 100]) {
    for (let i = 0; i < 8; i++) assert.ok(colors.includes('\x1b[' + (base + i) + 'm'));
  }
  const indices = Array.from(colors.matchAll(/\x1b\[48;5;(\d+)m/g), m => Number(m[1]));
  assert.deepEqual(indices, Array.from({ length: 256 }, (_, i) => i));
  assert.match(colors, /\x1b\[48;2;\d+;\d+;\d+m/);
  assert.match(colors, /\x1b\[0m\r\n  기본색/);
  assert.match(await send('style\r'), /\x1b\[4mUnderline\x1b\[0m/);
  assert.match(plain(await send('split\r')), /한글 정상  \|  UTF-8  \|  🚀/);
  assert.match(await send('lines\r'), /ABX\x08C/);
});

test('history, draft, completion, editing, raw key display and control keys', async t => {
  const { send, channel } = await open(t);
  assert.match(await send('status\r'), /연결 정상/);
  assert.match(await send('log\r'), /\[sample 5\]/);
  await send('echo draft\x1b[A', 'device> log');
  await send('\x1b[A', 'device> status');
  await send('\x1b[B', 'device> log');
  await send('\x1b[B', 'device> echo draft');
  assert.match(await send('\r'), /draft\r\n/);
  await send('sta\t', 'device> status');
  assert.match(await send('\r'), /연결 정상/);
  await send('echo ac\x1b[Db\r', 'abc\r\n');
  await send('keys\r', 'Ctrl+C');
  channel.write('\x1b');
  await send('[A', '1b 5b 41');
  await send('\x1b[B', '1b 5b 42');
  await send('\x03');
  assert.match(await send('echo 한글\r\n'), /한글/);
  const closed = once(channel, 'close');
  channel.write('exit\r');
  await closed;
});

test('full input line still accepts backspace and history stays session-local', async t => {
  const { send } = await open(t);
  const line = 'echo ' + 'a'.repeat(507);
  await send(line + 'x\x7fz\r', 'a'.repeat(506) + 'z\r\n');
  for (let i = 1; i <= 51; i++) await send('echo ' + i + '\r');
  await send('\x1b[A'.repeat(51) + '\r', '\r\n2\r\n');
  const other = await open(t);
  assert.doesNotMatch(await other.send('\x1b[A\r'), /echo/);
});

test('alternate screen, PTY resize, stream interruption and bounded burst', async t => {
  const { send, channel } = await open(t);
  assert.match(await send('size\r'), /xterm-256color.*80 cols.*24 rows/);
  await send('screen\r', '\x1b[?1049h');
  channel.setWindow(32, 105, 0, 0);
  await send('', '105 cols  ×  32 rows');
  assert.ok((await send('q')).includes('\x1b[?25h\x1b[?1049l'));
  await send('stream\r', '00001');
  await send('\x03');
  await send('progress\r', '0%');
  await send('\x03');
  assert.match(await send('burst 10001\r'), /1~10000/);
  const out = await send('burst 10000\r');
  assert.equal((out.match(/TEMP=/g) || []).length, 10000);
  assert.match(out, /전송 완료  10000건/);
  await send('screen\r', 'LIVE');
  channel.destroy();
  const second = await open(t);
  assert.match(await second.send('status\r'), /연결 정상/);
});

test('exec uses simulated commands only', async t => {
  const client = await connect(t);
  const call = command => new Promise((resolve, reject) => {
    client.exec(command, (err, channel) => {
      if (err) return reject(err);
      let text = '';
      channel.setEncoding('utf8').on('data', piece => { text += piece; });
      channel.on('close', code => resolve({ code, text }));
      channel.on('error', reject);
    });
  });
  assert.deepEqual(await call('echo ok'), { code: 0, text: 'ok\r\n' });
  assert.equal((await call('whoami')).code, 1);
  assert.equal((await call('keys')).code, 1);
});

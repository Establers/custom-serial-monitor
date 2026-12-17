const { createInterface, emitKeypressEvents } = require('node:readline');
const { PassThrough } = require('node:stream');
const { welcome, play } = require('./samples.cjs');

const commands = 'demo colors style unicode lines split progress screen size keys stream burst echo clear help log status exit'.split(' ');
const limit = 512;
const safe = text => text.replace(/[\x00-\x1f\x7f-\x9f]/g, '');

function parse(line) {
  const text = safe(line).trim();
  const command = text.split(/\s/, 1)[0];
  return [command.toLowerCase(), text.slice(command.length).trimStart()];
}

function finish(channel, code = 0) {
  if (channel.destroyed || channel.writableEnded) return;
  channel.exit(code);
  channel.end();
}

async function execute(channel, pty, line) {
  const [command, arg] = parse(line.slice(0, limit));
  const job = new AbortController();
  channel.once('close', () => job.abort());
  try {
    if (command === 'keys' || command === 'screen') {
      channel.write('대화형 셸에서 실행하세요.\r\n');
      return finish(channel, 1);
    }
    if (command !== 'exit') await play(channel, pty, command, arg, job.signal);
    finish(channel, commands.includes(command) ? 0 : 1);
  } catch (err) {
    if (!job.signal.aborted) {
      console.error(err.message);
      finish(channel, 1);
    }
  }
}

function shell(channel, pty) {
  // Route key inspection and cancellation before passing ordinary keys to readline.
  channel.columns = pty.cols;
  const editor = createInterface({
    input: new PassThrough(), output: channel, terminal: true,
    prompt: 'device> ', historySize: 0
  });
  const history = [];
  let index = 0, draft = '', job, active = '', closed = false, prevCR = false;
  const writable = () => !closed && !channel.destroyed && !channel.writableEnded;

  function replaceLine(text) {
    editor.line = text;
    editor.cursor = text.length;
    editor.prompt(true);
  }

  function recall(step) {
    const next = Math.max(0, Math.min(history.length, index + step));
    if (next === index) return;
    if (index === history.length) draft = editor.line;
    index = next;
    replaceLine(history[index] ?? draft);
  }

  function complete() {
    const choices = commands.filter(name => name.startsWith(editor.line.toLowerCase()));
    if (choices.length === 1) return replaceLine(choices[0]);
    if (choices.length) {
      channel.write('\r\n' + choices.join('  ') + '\r\n');
      editor.prompt(true);
    }
  }

  function close() {
    if (closed) return;
    closed = true;
    job?.abort();
    editor.close();
  }
  channel.once('close', close);
  channel.once('end', () => { close(); finish(channel); });

  function cancel() {
    if (!writable()) return;
    if (job) return job.abort();
    active = '';
    index = history.length;
    editor.line = draft = '';
    editor.cursor = 0;
    channel.write('^C\r\n');
    editor.prompt();
  }

  async function submit(line) {
    const [command, arg] = parse(line);
    if (command === 'exit') {
      channel.write('Bye!\r\n');
      close();
      return finish(channel);
    }
    line = line.trim();
    if (line && line !== history.at(-1)) {
      history.push(line);
      if (history.length > 50) history.shift();
    }
    index = history.length;
    draft = '';
    if (!command) return editor.prompt();
    if (command === 'keys') {
      active = command;
      channel.write('키 이름과 UTF-8 바이트를 표시합니다. Ctrl+C로 나가세요.\r\n');
      return;
    }
    const timed = ['demo', 'split', 'progress', 'screen', 'stream', 'burst'].includes(command);
    const task = new AbortController();
    if (timed) {
      active = command;
      job = task;
    }
    try {
      const result = play(channel, pty, command, arg, task.signal);
      if (!timed) editor.prompt();
      await result;
    } catch (err) {
      if (writable()) channel.write('\x1b[0m\r\n' + (task.signal.aborted ? '중지했습니다.' : '출력 오류') + '\r\n');
      if (!task.signal.aborted) console.error(err.message);
    } finally {
      if (timed) {
        active = '';
        job = undefined;
        if (writable()) editor.prompt();
      }
    }
  }

  editor.on('line', line => {
    submit(line).catch(err => {
      console.error(err.message);
      close();
      finish(channel, 1);
    });
  });
  channel.write(welcome);
  editor.prompt();
  emitKeypressEvents(channel);
  channel.on('keypress', (ch, key) => {
    if (!writable()) return;
    if (ch === '\x03') return cancel();
    if (ch === '\n' && prevCR && active !== 'keys') { prevCR = false; return; }
    prevCR = ch === '\r';
    if (active === 'keys') {
      const bytes = Buffer.from(key.sequence).toString('hex').match(/../g)?.join(' ');
      const name = key.name || ch || 'unknown';
      channel.write('  ' + safe(name).padEnd(12) + '  ' + bytes + '\r\n');
      return;
    }
    if (active) {
      if (ch === 'q' && active === 'screen') cancel();
      return;
    }
    if (key.name === 'up') return recall(-1);
    if (key.name === 'down') return recall(1);
    if (key.name === 'tab') return complete();
    if (ch === '\x04' && !editor.line) {
      channel.write('\r\n');
      return editor.emit('line', 'exit');
    }
    // Keep process suspension and clipboard-style inserts out of this test shell.
    if (key.meta || ch === '\x1a' || ch === '\x19') return;
    if (ch && ch >= ' ' && ch !== '\x7f' && editor.line.length + ch.length > limit) return;
    if (ch && /[\x80-\x9f]/.test(ch)) return;
    channel.columns = pty.cols;
    editor.write(ch, key);
  });
  return cancel;
}

module.exports = { shell, execute };

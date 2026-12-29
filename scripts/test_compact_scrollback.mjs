import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
import { createHash } from 'node:crypto';
import { readFileSync } from 'node:fs';
import { test } from 'node:test';

const require = createRequire(import.meta.url);
const { Terminal } = require('../SerialMonitor.WinUI/Assets/xterm/xterm.js');
const { install, pack, unpack } = require('../SerialMonitor.WinUI/Assets/xterm/compact-scrollback.js');
const write = (terminal, text) => new Promise(resolve => terminal.write(text, resolve));

test('xterm dependency is pinned to the cell layout validated by these tests', () => {
  // Git may check this JavaScript out with CRLF on Windows. Pin the code, while
  // accepting the checkout's line-ending convention without changing the asset.
  const source = readFileSync(new URL('../SerialMonitor.WinUI/Assets/xterm/xterm.js', import.meta.url), 'utf8')
    .replace(/\r\n/g, '\n');
  assert.equal(createHash('sha256').update(source).digest('hex'),
    '14903579ff54664cd72f8e8699e6961a6272c21863ec1c3b118cdc8af5d4a972',
    'An xterm update requires reviewing the compact adapter and rerunning the differential and memory tests.');
});

test('cell compression round-trips all uint32 bits, long runs and incompressible data', () => {
  let seed = 431;
  for (const cols of [0, 1, 80, 120, 512, 4096]) {
    const data = new Uint32Array(cols * 3);
    for (let i = 0; i < data.length; i++) {
      seed = (Math.imul(seed, 1664525) + 1013904223) >>> 0;
      data[i] = seed;
    }
    assert.deepEqual(unpack(pack(data)), data);
    assert.ok(pack(data).byteLength <= data.byteLength + 1);
    data.fill(0xffffffff);
    assert.deepEqual(unpack(pack(data)), data);
  }
});

function compare(actual, expected) {
  for (const name of ['normal', 'alt']) {
    const a = actual._core._bufferService.buffers[name];
    const b = expected._core._bufferService.buffers[name];
    assert.equal(a.lines.length, b.lines.length, name);
    for (const key of ['x', 'y', 'ybase', 'ydisp']) assert.equal(a[key], b[key], key);
    for (let i = 0; i < a.lines.length; i++) {
      const left = a.lines.get(i), right = b.lines.get(i);
      assert.equal(left.length, right.length, `width row ${i}`);
      assert.equal(left.isWrapped, right.isWrapped, `wrap row ${i}`);
      assert.deepEqual(left._data, right._data, `cells row ${i}`);
      assert.deepEqual(left._combined, right._combined, `combined row ${i}`);
      assert.deepEqual(left._extendedAttrs, right._extendedAttrs, `attributes row ${i}`);
      assert.equal(left.translateToString(true), right.translateToString(true), `text row ${i}`);
    }
  }
}

test('painting plain and colored ASCII history reads packed cells without inflating scrollback', async () => {
  const options = { cols: 45, rows: 3, scrollback: 100 };
  const terminal = new Terminal(options), native = new Terminal(options);
  const storage = install(terminal, { hotRows: 0, cacheRows: 2 });
  try {
    const text = 'plain \r\n\x1b[1;38;2;120;130;255;48;5;4mCOLOR\x1b[0m\r\n\r\n' +
      '한글🙂 e\u0301\r\n' + 'next\r\n'.repeat(5);
    await Promise.all([write(terminal, text), write(native, text)]);
    storage.compact(Infinity, Infinity);
    const a = terminal._core._bufferService.buffer.lines;
    const b = native._core._bufferService.buffer.lines;
    for (let y = 0; y < 4; y++) {
      const row = a.get(y), expected = b.get(y);
      const packed = row._packedCells;
      assert.equal(row.getNoBgTrimmedLength(), expected.getNoBgTrimmedLength());
      for (let x = 0; x < options.cols; x++) {
        assert.deepEqual(row.loadCell(x, {}), expected.loadCell(x, {}));
      }
      if (y < 3) assert.ok(packed && row._packedCells === packed, 'ASCII row stays packed');
    }
    // Once mutated, the renderer must read the new dense values.
    a.get(0)._data[0] = 0x40005a;
    assert.equal(a.get(0).loadCell(0, {}).content, 0x40005a);
  } finally { storage.dispose(); terminal.dispose(); native.dispose(); }
});

test('first restore after reset archives complete rows and keeps a native cursor through fallback and resize', async () => {
  require('../SerialMonitor.WinUI/Assets/xterm/line-highlighting.js');
  require('../SerialMonitor.WinUI/Assets/xterm/snapshot-history.js');
  const options = { cols: 31, rows: 9, scrollback: 150, convertEol: true };
  const actual = new Terminal(options), expected = new Terminal(options);
  const compact = install(actual, { hotRows: 4, cacheRows: 4 });
  const row = (i, text) => '\x1b]777;' + i + ',-101\x07' + text + '\r\n';
  const prefix = Array.from({ length: 64 }, (_, i) =>
    row(i+1, i%3 === 0 ? 'x'.repeat(32) : i%3 === 1 ? '\x1b[31m한글 RED\x1b[0m' : '')).join('');
  const tail = row(65, 'tab\t🙂') + 'ordinary\r\n'.repeat(10) + 'partial';
  const pack = (text, record) =>
    globalThis.SerialMonitorSnapshotHistory.appendPrefix(actual, compact, text, record, true);
  try {
    await Promise.all([write(actual, 'discard me'), write(expected, 'discard me')]);
    actual.reset();
    expected.reset();
    let packed;
    const rest = pack(prefix + tail, entries => { packed = entries; });
    assert.equal(rest, tail);
    assert.equal(packed.length, 86);
    assert.equal(packed.filter(r => !r.wrapped).length, 64);
    assert.equal(actual.buffer.active.baseY + actual.buffer.active.cursorY, 86);
    await Promise.all([write(actual, rest), write(expected, prefix + tail)]);
    compare(actual, expected);
    for (const term of [actual, expected]) term.resize(19, 11);
    await Promise.all([actual, expected].map(t => write(t, ' end\r\n' + 'more\r\n'.repeat(100))));
    compact.compact(Infinity, Infinity);
    compare(actual, expected);
    actual.reset();
    await write(actual, 'already visible\r');
    const input = prefix + tail;
    assert.equal(pack(input, () => assert.fail('overwrote a nonempty viewport')), input);
    assert.equal(actual.buffer.active.getLine(0).translateToString(true), 'already visible');
  } finally { compact.dispose(); actual.dispose(); expected.dispose(); }
});

test('snapshot history matches the native parser through wrapping, fallback, live RX, reflow and eviction', async () => {
  require('../SerialMonitor.WinUI/Assets/xterm/line-highlighting.js');
  require('../SerialMonitor.WinUI/Assets/xterm/snapshot-history.js');
  const options = { cols: 40, rows: 8, scrollback: 200, convertEol: true };
  const actual = new Terminal(options), expected = new Terminal(options);
  const compact = install(actual, { hotRows: 4, cacheRows: 4, onError(error) { throw error; } });
  const both = async (text, tail = text) => {
    await Promise.all([write(actual, tail), write(expected, text)]);
    compact.compact(Infinity, Infinity);
    compare(actual, expected);
  };
  let id = 9007199254740993n;
  const line = text => `\x1b]777;${id++},-123\x07${text}\r\n`;
  const append = (text, record = () => assert.fail('expected native fallback')) =>
    globalThis.SerialMonitorSnapshotHistory.appendPrefix(actual, compact, text, record);
  try {
    const warmup = Array.from({ length: 12 }, (_, i) => line('seed ' + i)).join('');
    assert.equal(append(warmup), warmup);
    await both(warmup);
    const firstId = id;
    const prefix = [
      '', '   ', 'a'.repeat(39), 'b'.repeat(40), 'c'.repeat(41), 'd'.repeat(80),
      '한글 \x1b[31mRED\x1b[0m', '\x1b[38;5;16;48;5;19m한글\x1b[0m',
      '\x1b[36mTX \x1b[38;2;207;232;255m[OK]\x1b[0m end', '한'.repeat(20)
    ].map(line).join('');
    const tail = line('tab\tstop') + line('e\u0301 🙂') + warmup + line('partial').slice(0, -2);
    const chunk = prefix + tail;
    let records;
    const parsedTail = append(chunk, rows => { records = rows; });
    assert.equal(parsedTail, tail);
    assert.equal(records.length, 12);
    assert.deepEqual(records.filter(r => !r.wrapped).map(r => [r.id, r.timestamp]),
      Array.from({ length: 10 }, (_, i) => [String(firstId + BigInt(i)), -123]));
    await both(chunk, parsedTail);
    assert.equal(append(warmup), warmup);
    await both(' more RX\r\n');
    for (const payload of ['🙂', 'e\u0301', '\x1b[1mbold\x1b[0m', '\x1b[36mopen', '한'.repeat(21)]) {
      const unsupported = line(payload) + warmup;
      assert.equal(append(unsupported), unsupported);
    }
    await both('\x1b[31mnon-default\r\n');
    assert.equal(append(warmup), warmup);
    await both('\x1b[0m');
    for (const cols of [28, 320]) {
      actual.resize(cols, 8);
      expected.resize(cols, 8);
      compare(actual, expected);
    }
    const more = Array.from({ length: 230 }, (_, i) => line('new ' + i)).join('');
    const rest = append(more, rows => assert.ok(rows.length > 100));
    assert.ok(rest.length > 0 && rest.length < more.length);
    await both(more, rest);
    assert.equal(append(warmup), warmup);
    await both('live\r\n'.repeat(210));
  } finally {
    compact.dispose(); actual.dispose(); expected.dispose();
  }
});

test('compact history matches native xterm through rollover, Unicode, reflow, edits, alternate screen and clear', async () => {
  const options = { cols: 80, rows: 20, scrollback: 1200, allowProposedApi: true };
  const actual = new Terminal(options), expected = new Terminal(options);
  // Small cache forces eviction during reflow and scans.
  const compact = install(actual, { hotRows: 8, cacheRows: 8, onError(error) { throw error; } });
  async function both(text) {
    await Promise.all([write(actual, text), write(expected, text)]);
    compact.compact(Infinity, Infinity);
  }
  try {
    for (let pass = 0; pass < 3; pass++) {
      await both(Array.from({ length: 900 }, (_, i) =>
        `\x1b[38;2;${i % 256};128;64m${pass}:${i} 한글 中文 😀 e\u0301\t` +
        `\x1b[4:3m${'abc '.repeat(i % 40)}\x1b[0m\r\n`).join(''));
      compare(actual, expected);
      actual.resize(37, 25); expected.resize(37, 25);
      compact.compact(Infinity, Infinity);
      compare(actual, expected);
      actual.resize(132, 15); expected.resize(132, 15);
      compact.compact(Infinity, Infinity);
      compare(actual, expected);
      await both('\x1b[H\x1b[2Linsert\x1b[3P\x1b[4@\x1b[2M\x1b[0J');
      compare(actual, expected);
    }
    await both('\x1b[?1049hAlternate\r\n\x1b[31mred\x1b[0m\x1b[?1049l');
    compare(actual, expected);
    actual.options.scrollback = 100; expected.options.scrollback = 100;
    compact.compact(Infinity, Infinity);
    compare(actual, expected);
    actual.options.scrollback = 1800; expected.options.scrollback = 1800;
    await both('after capacity change\r\n'.repeat(500));
    compare(actual, expected);
    actual.clear(); expected.clear();
    await both('after clear\r\n'.repeat(250));
    compare(actual, expected);
    actual.reset(); expected.reset();
    await both('after reset\r\n'.repeat(250));
    compare(actual, expected);
  } finally {
    compact.dispose(); actual.dispose(); expected.dispose();
  }
});

test('height changes compact newly hidden rows without revisiting cold history', async () => {
  const terminal = new Terminal({ cols: 80, rows: 30, scrollback: 10_000 });
  const compact = install(terminal, { hotRows: 8, onError(error) { throw error; } });
  try {
    await write(terminal, 'packet\r\n'.repeat(1000));
    compact.compact(Infinity, Infinity);
    const { lines, ybase } = terminal._core._bufferService.buffers.normal;
    const get = lines.get.bind(lines);
    let coldReads = 0;
    lines.get = index => {
      if (index < 500) coldReads++;
      return get(index);
    };
    terminal.resize(80, 12);
    assert.ok(get(ybase)._packedCells, 'Lines leaving the hot region are still archived');
    terminal.resize(80, 32);
    assert.equal(coldReads, 0);
  } finally { compact.dispose(); terminal.dispose(); }
});

test('live height changes reuse linear storage and preserve native scrollback through rollover', async () => {
  const options = { cols: 60, rows: 20, scrollback: 300, allowProposedApi: true };
  const actual = new Terminal(options), expected = new Terminal(options);
  const compact = install(actual, { hotRows: 8, cacheRows: 8, onError(error) { throw error; } });
  const lines = () => actual._core._bufferService.buffers.normal.lines;
  const both = text => Promise.all([write(actual, text), write(expected, text)]);
  function resize(rows) {
    compact.withRowCapacity(rows, () => actual.resize(actual.cols, rows));
    expected.resize(expected.cols, rows);
    assert.equal(lines().maxLength, actual.options.scrollback + rows);
    assert.equal(lines()._array.length, lines().maxLength);
    compare(actual, expected);
  }
  try {
    await both('seed 한글\r\n'.repeat(180));
    compact.compact(Infinity, Infinity);
    const storage = lines()._array;
    for (const rows of [30, 8, 32, 20]) resize(rows);
    assert.equal(lines()._array, storage);
    compact.withRowCapacity(40, () => {});
    assert.equal(lines().maxLength, 320, 'A skipped fit must leave the original limit');
    assert.throws(() => compact.withRowCapacity(11, () => { throw new Error('fit failed'); }), /fit failed/);
    assert.equal(lines().maxLength, 320);
    await both(Array.from({ length: 520 }, (_, i) => `packet ${i} 한글\r\n`).join(''));
    actual.scrollToLine(70); expected.scrollToLine(70);
    assert.ok(lines()._startIndex > 0);
    const wrapped = lines()._array;
    resize(36);
    assert.notEqual(lines()._array, wrapped, 'A wrapped ring stays on the native resize path');
    const full = lines()._array;
    resize(5);
    assert.notEqual(lines()._array, full, 'Shrinking past live rows uses native trimming');
    await both('live\r\n'.repeat(180));
    resize(27);
    await both('\x1b[?1049hAlternate\r\n');
    resize(18);
    await both('\x1b[?1049l');
    actual.reset(); expected.reset();
    resize(28);
  } finally { compact.dispose(); actual.dispose(); expected.dispose(); }
});

test('reading and copying old history keeps decompressed storage bounded', async () => {
  const terminal = new Terminal({ cols: 120, rows: 20, scrollback: 10_000 });
  const compact = install(terminal, { hotRows: 16, cacheRows: 32, onError(error) { throw error; } });
  try {
    await write(terminal, 'retained history with color \x1b[31mred\x1b[0m\r\n'.repeat(10_100));
    compact.compact(Infinity, Infinity);
    const lines = terminal._core._bufferService.buffers.normal.lines;
    for (let pass = 0; pass < 2; pass++) {
      for (let i = 0; i < lines.length - 20; i++) {
        assert.match(lines.get(i).translateToString(true), /retained history with color red/);
      }
      let dense = 0, packedBytes = 0;
      for (let i = 0; i < lines.length; i++) {
        const line = lines.get(i);
        if (line._denseCells) dense++;
        packedBytes += line._packedCells?.byteLength ?? 0;
      }
      assert.ok(dense <= 32);
      assert.ok(packedBytes < 10_000 * 150);
    }
  } finally {
    compact.dispose(); terminal.dispose();
  }
});

test('a background compaction failure is reported once and preserves the original row', async () => {
  const terminal = new Terminal({ cols: 80, rows: 20, scrollback: 1000 });
  const errors = [];
  const compact = install(terminal, { onError: error => errors.push(error.message) });
  try {
    await write(terminal, 'original row\r\n'.repeat(800));
    const lines = terminal._core._bufferService.buffers.normal.lines;
    const first = lines.get(0), data = first._data;
    Object.defineProperty(first, '_data', { configurable: true, get() { throw new Error('simulated compression error'); } });
    compact.compact(0); // Exercise the timer callback, outside the write try/catch.
    await new Promise(resolve => setTimeout(resolve, 30));
    assert.deepEqual(errors, ['simulated compression error']);
    assert.equal(lines.get(0), first);
    Object.defineProperty(first, '_data', { configurable: true, writable: true, value: data });
    compact.compact();
    assert.equal(errors.length, 1);
    await write(terminal, 'still receiving\r\n');
    assert.equal(lines.get(lines.length - 2).translateToString(true), 'still receiving');
  } finally {
    compact.dispose(); terminal.dispose();
  }
});

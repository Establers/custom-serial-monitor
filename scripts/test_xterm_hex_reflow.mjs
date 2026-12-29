// Run: node --test scripts/test_xterm_hex_reflow.mjs
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
import { test } from 'node:test';

const require = createRequire(import.meta.url);
const { Terminal } = require('../SerialMonitor.WinUI/Assets/xterm/xterm.js');
const { install } = require('../SerialMonitor.WinUI/Assets/xterm/compact-scrollback.js');
const { create } = require('../SerialMonitor.WinUI/Assets/xterm/hex-reflow.js');
const delay = ms => new Promise(resolve => setTimeout(resolve, ms));
const write = (term, text) => new Promise(resolve => term.write(text, resolve));
const records = (count, start = 0) => Array.from({ length: count }, (_, i) => {
  const id = start + i;
  const color = id % 31 === 0;
  return (color ? '\x1b[31m' : '') + `RX < ${id} ` + 'AB '.repeat(32) +
    (color ? '\x1b[0m' : '') + (id % 71 === 0 ? '한글 e\u0301' : '') + '\r\n';
}).join('');

function fixture(scrollback = 18_000) {
  const options = { cols: 140, rows: 24, scrollback };
  const actual = new Terminal(options), native = new Terminal(options);
  const errors = [];
  const storage = install(actual, { onError: error => errors.push(error) });
  let size, retries = 0;
  const flow = create(actual, storage, {
    dimensions: () => size, retry: () => retries++, onError: error => errors.push(error)
  });
  function start(cols, rows = actual.rows) {
    size = { cols, rows };
    assert.equal(flow.request(), true);
  }
  async function compare() {
    const deadline = Date.now() + 10000;
    while (actual.cols !== size.cols && !errors.length && Date.now() < deadline) await delay(5);
    assert.deepEqual(errors, []);
    assert.equal(retries, 0);
    native.resize(size.cols, size.rows);
    assert.equal(actual.cols, native.cols);
    assert.equal(actual.rows, native.rows);
    const a = actual._core._bufferService.buffer, b = native._core._bufferService.buffer;
    for (const key of ['x', 'y', 'ybase', 'ydisp', 'savedX', 'savedY']) assert.equal(a[key], b[key], key);
    assert.equal(a.lines.length, b.lines.length);
    for (let i = 0; i < a.lines.length; i++) {
      const x = a.lines.get(i), y = b.lines.get(i);
      assert.equal(x.isWrapped, y.isWrapped, `wrap row ${i}`);
      assert.equal(x.translateToString(true), y.translateToString(true), `text row ${i}`);
      assert.deepEqual(x._data, y._data, `cells row ${i}`);
    }
  }
  return {
    actual, native, start, compare, flow, errors, retries: () => retries,
    async append(text) {
      await Promise.all([write(actual, text), write(native, text)]);
      storage.compact(Infinity, Infinity);
    },
    dispose() { flow.dispose(); storage.dispose(); actual.dispose(); native.dispose(); }
  };
}

test('large HEX fits match native cells, wrapping, colors, cursor and scroll position during RX', async () => {
  const f = fixture();
  try {
    await f.append(records(5000));
    f.start(60);
    await f.append(records(30, 5000) + 'partial');
    await f.compare();
    await f.append(' end\r\n');
    f.actual.scrollToLine(321); f.native.scrollToLine(321);
    f.start(144);
    await f.compare();
    f.start(56, 31);
    await f.compare();
  } finally { f.dispose(); }
});

test('a full ring keeps the same rows as native xterm after eviction and further writes', async () => {
  const f = fixture(5100);
  try {
    await f.append(records(5500));
    f.start(60);
    await f.append(records(25, 5500));
    await f.compare();
    await f.append(records(5, 5525));
    f.start(48);
    await f.compare();
  } finally { f.dispose(); }
});

test('terminal logs keep tabs, bracket colors, wide characters and unfinished RX across width changes', async () => {
  const f = fixture(24000);
  try {
    const row = i => 'RX < ' + i + '\t' + '\x1b[38;2;207;232;255m[상태]\x1b[0m ' +
      'column '.repeat(i % 19) + 'e\u0301 🙂\t한글\r\n';
    await f.append(Array.from({ length: 4600 }, (_, i) => row(i)).join(''));
    f.start(53);
    await f.append(row(4600) + 'unfinished');
    await f.compare();
    await f.append(' RX end\r\n');
    f.actual.scrollToLine(750); f.native.scrollToLine(750);
    f.start(130, 31);
    await f.compare();
  } finally { f.dispose(); }
});

test('obsolete and disposed reflows never overwrite the latest viewport', async () => {
  const f = fixture();
  try {
    await f.append(records(5000));
    f.start(40);
    f.start(95);
    await f.compare();
    f.start(70);
    f.flow.dispose();
    await delay(100);
    assert.equal(f.actual.cols, 95);
    assert.deepEqual(f.errors, []);
  } finally { f.dispose(); }
});

test('a late rule update or buffer reset invalidates staged rows before they can replace live data', async () => {
  const f = fixture();
  try {
    await f.append(records(9000));
    f.start(40);
    f.flow.changed(0);
    await delay(60);
    assert.equal(f.retries(), 1);
    assert.equal(f.actual.cols, 140);
    f.start(70);
    f.actual.reset();
    await write(f.actual, 'new session\r\n');
    await delay(60);
    assert.equal(f.retries(), 2);
    assert.deepEqual(f.errors, []);
    assert.equal(f.actual.cols, 140);
    assert.equal(f.actual.buffer.active.getLine(0).translateToString(true), 'new session');
  } finally { f.dispose(); }
});

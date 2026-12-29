// Run: node --test scripts/test_xterm_fit.mjs
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { runInNewContext } from 'node:vm';
import { test } from 'node:test';

const html = readFileSync(new URL('../SerialMonitor.WinUI/Assets/xterm/index.html', import.meta.url), 'utf8');
const fitStart = html.indexOf('    window.serialMonitorFit = function');
const fitEnd = html.indexOf('    let logicalLineStartRowsCache', fitStart);
const start = html.indexOf('    let pendingFit = 0;');
const end = html.indexOf('    function clearNavigationHighlight()', start);
assert.ok(fitStart >= 0 && fitEnd > fitStart && start > fitEnd && end > start);

function fixture() {
  let now = 0, nextId = 0, fits = 0;
  const timers = new Map();
  const terminal = { cols: 100, rows: 12 };
  const size = { cols: 80, rows: 12 };
  const fitAddon = {
    proposeDimensions: () => size,
    fit() { fits++; Object.assign(terminal, size); }
  };
  const window = {
    clearTimeout: id => timers.delete(id),
    setTimeout(callback, delay) {
      const id = ++nextId;
      timers.set(id, { at: now + delay, callback });
      return id;
    }
  };
  const context = { window, terminal, fitAddon, compactScrollback: { withRowCapacity: (_, fit) => fit() },
    directInputSessionId: 0, hexSelectionHintEnabled: false, hexReflow: { cancel() {}, request() { return false; } } };
  runInNewContext(html.slice(fitStart, fitEnd) + html.slice(start, end), context);
  return {
    window, terminal, size, queue: context.queueViewportFit, fits: () => fits, pending: () => timers.size,
    advance(ms) {
      const target = now + ms;
      while (true) {
        const next = [...timers].sort((a, b) => a[1].at - b[1].at)[0];
        if (!next || next[1].at > target) break;
        now = next[1].at;
        timers.delete(next[0]);
        next[1].callback();
      }
      now = target;
    }
  };
}

test('height samples follow the latest rows without waiting for release or applying an intervening width', () => {
  const f = fixture();
  f.size.cols = f.terminal.cols;
  for (let i = 0; i < 40; i++) {
    f.size.rows = 13 + i;
    f.queue();
    f.advance(4);
  }
  assert.equal(f.terminal.rows, 52);
  assert.equal(f.fits(), 5, 'One resize per 32 ms while moving');
  f.size.rows = 25;
  f.queue();
  f.size.cols = 60;
  f.queue();
  f.advance(50);
  assert.equal(f.terminal.cols, 100, 'A pending row update must not reflow history');
  f.advance(200);
  assert.deepEqual(f.terminal, f.size);
  assert.equal(f.pending(), 0, 'No polling when the pointer stops or capture is lost');
});

test('side dragging at 25 Hz defers expensive history reflow until the viewport settles', () => {
  const f = fixture();
  for (let i = 0; i < 100; i++) {
    f.queue();
    assert.equal(f.pending(), 2, 'One row sample and one trailing fit');
    f.advance(40);
  }
  assert.equal(f.fits(), 0, 'Dragging must not reflow all historical rows at each pointer step');
  f.advance(200);
  assert.equal(f.fits(), 1);
  assert.equal(f.pending(), 0);
});

test('native fit requests and browser resize events share one trailing fit', () => {
  const f = fixture();
  for (let i = 0; i < 100; i++) {
    f.window.serialMonitorRequestFit();
    f.advance(15);
    f.queue();
    f.advance(35);
  }
  assert.equal(f.fits(), 0);
  f.advance(200);
  assert.equal(f.fits(), 1);
  f.window.serialMonitorRequestFit();
  f.advance(200);
  assert.equal(f.fits(), 2, 'Later requests must still fit the final size');
});

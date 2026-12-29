// Isolated real-renderer regression for the host's streamed replacement protocol.
const assert = require('node:assert/strict');
const path = require('node:path');
const { pathToFileURL } = require('node:url');
const { chromium } = require('playwright');

// Exercise the same million-row buffer after live RX has wrapped its ring.
async function checkPanelResize(page) {
  async function resize(height) {
    await page.setViewportSize({ width: 1400, height });
    await page.waitForFunction(() => terminal.rows === fitAddon.proposeDimensions().rows);
    return page.evaluate(async () => {
      await new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)));
      const rows = [...document.querySelectorAll('.xterm-rows > div')];
      const buffer = terminal.buffer.active;
      return {
        first: rows[0].textContent.trim(),
        lastPacket: rows.at(-2).textContent.trim(),
        fromEnd: buffer.baseY - buffer.viewportY,
        cursorAtEnd: !!rows.at(-1).querySelector('.xterm-cursor')
      };
    });
  }

  await page.evaluate(() => {
    terminal.focus(); // xterm only paints its cursor after first focus.
    terminal.scrollToLine(500_000);
  });
  const middle = await resize(850);
  assert.match(middle.first, /^packet 500\d{3} /);
  // Shrinking a full ring trims its head. Keep the same packet, not its old index.
  assert.equal((await resize(530)).first, middle.first);
  assert.equal((await resize(850)).first, middle.first);

  await page.evaluate(() => terminal.scrollToTop());
  const first = await resize(850);
  await resize(1100);
  assert.equal((await resize(850)).first, first.first, 'Reopening tools skipped the oldest rows');

  await page.evaluate(() => terminal.scrollToBottom());
  for (const height of [850, 1100, 850, 530, 850]) {
    const view = await resize(height);
    assert.equal(view.fromEnd, 0);
    assert.equal(view.lastPacket, 'live 499');
    assert.ok(view.cursorAtEnd, 'The cursor should stay on the last rendered row');
  }
  await page.evaluate(() => terminal.scrollLines(-1));
  assert.equal((await resize(850)).fromEnd, 1, 'One scroll step must still move one row');
  // The taller viewport temporarily includes the tail while reading just above it.
  await resize(1100);
  assert.equal((await resize(850)).fromEnd, 1);

  await resize(1100);
  await page.evaluate(() => terminal.scrollLines(-3));
  const chosen = await resize(1100);
  assert.equal(chosen.fromEnd, 3);
  assert.equal((await resize(850)).first, chosen.first, 'A new scroll overrides the saved row');

  await page.evaluate(() => terminal.scrollToLine(terminal.buffer.active.baseY - 1));
  await resize(1100);
  await page.evaluate(() => window.serialMonitorScrollToBottomIfFollowing());
  assert.equal((await resize(850)).fromEnd, 0, 'Explicit follow overrides the saved row');

  // Expanding the screen can expose the tail without the reader choosing it.
  // Exercise both a short append and enough RX to evict rows from the ring.
  async function receive(count, follow = false) {
    const ack = await page.evaluate(({ count, follow }) => new Promise(resolve => {
      window.recoveryAcks.set(1002, resolve);
      window.serialMonitorAppendLog('new RX\r\n'.repeat(count), follow, 1002);
    }), { count, follow });
    assert.equal(ack.success, true, ack.error);
  }

  await page.evaluate(() => {
    window.serialMonitorSetAutoScrollEnabled(false);
    terminal.scrollLines(-3);
  });
  await resize(1200);
  await receive(10);
  await page.evaluate(() => terminal.scrollLines(-5));
  const manual = await resize(1200);
  assert.equal(manual.fromEnd, 15);
  await receive(10);
  assert.equal((await resize(850)).first, manual.first, 'Manual scroll during RX overrides the old row');

  for (const count of [10, 100]) {
    await page.evaluate(() => {
      window.serialMonitorScrollToBottom();
      terminal.scrollLines(-3);
    });
    const reading = await resize(850);
    assert.equal(reading.fromEnd, 3);
    const expanded = await resize(1200);
    assert.equal(expanded.fromEnd, 0);
    await receive(count);
    assert.equal((await resize(1200)).first, expanded.first, 'RX moved the expanded viewport');
    const restored = await resize(850);
    assert.equal(restored.first, reading.first);
    assert.equal(restored.fromEnd, count + 3, 'RX lost the reading position');
  }

  await page.evaluate(() => terminal.scrollToLine(terminal.buffer.active.baseY - 3));
  await resize(1200);
  await page.evaluate(() => window.serialMonitorScrollToBottom());
  await receive(10);
  assert.equal((await resize(850)).fromEnd, 0, 'Explicit latest must resume following');

  await page.evaluate(() => {
    window.serialMonitorSetAutoScrollEnabled(true);
    terminal.scrollLines(-3);
  });
  await resize(1200);
  await receive(10, true);
  assert.equal((await resize(850)).fromEnd, 0, 'Automatic following must still work');

  // On a short history both the expanded screen and a cleared buffer start
  // at row zero. A pending reading position must not survive Clear.
  const rows = await page.evaluate(() => {
    window.serialMonitorSetAutoScrollEnabled(false);
    window.serialMonitorClear();
    return terminal.rows;
  });
  await receive(rows + 4);
  await page.evaluate(() => terminal.scrollLines(-3));
  await resize(1200);
  await page.evaluate(() => window.serialMonitorClear());
  await resize(850);
  await receive(100);
  assert.equal((await resize(850)).fromEnd, 0, 'Clear must discard the old reading position');
}

(async () => {
  const browser = await chromium.launch({ channel: 'msedge', headless: true });
  try {
    const page = await browser.newPage({ viewport: { width: 1400, height: 850 } });
    const errors = [];
    page.on('pageerror', error => errors.push(error.message));
    await page.addInitScript(() => {
      window.recoveryAcks = new Map();
      window.chrome ??= {};
      window.chrome.webview = { postMessage(message) {
        if (message.type === 'xtermAppendCompleted') {
          window.recoveryAcks.get(message.requestId)?.(message);
          window.recoveryAcks.delete(message.requestId);
        } else if (message.type === 'xtermHistoryError') throw new Error(message.error);
      } };
    });
    await page.goto(pathToFileURL(path.resolve(__dirname, '../SerialMonitor.WinUI/Assets/xterm/index.html')).href);
    await page.waitForSelector('.xterm-screen');
    await page.evaluate(async () => {
      // Exercise the actual replacement bridge, including the handoff to native
      // parsing and the logical-to-physical row index after a soft wrap.
      const send = (text, id) => new Promise((resolve, reject) => {
        window.recoveryAcks.set(id, message => message.success ? resolve() : reject(Error(message.error)));
        window.serialMonitorQueueReplaceChunk(text);
        window.serialMonitorCommitReplaceLog(false, id);
      });
      const line = (id, text) => `\x1b]777;${id},${1700000000000 + id}\x07${text}\r\n`;
      const block = first => Array.from({ length: 200 }, (_, i) => line(first + i, 'row ' + (first + i))).join('');
      window.serialMonitorSetScrollback(1000);
      window.serialMonitorBeginReplaceLog();
      await send(block(1), 1);
      const wrap = 'x'.repeat(terminal.cols + 3);
      await send(line(201, wrap) + line(202, '한글') + block(203) + line(403, '🙂') + block(404), 2);
      const lines = terminal._core._bufferService.buffers.normal.lines;
      if (lines.get(200)._packedCells?.[0] !== 2) throw Error('Expected fast ASCII history');
      for (const [id, row, text] of [[201, 200, wrap.slice(0, -3)], [202, 202, '한글'],
        [302, 302, 'row 302'], [403, 403, '🙂'], [603, 603, 'row 603']]) {
        const index = navigationRows.indexById(String(id));
        if (index !== id - 1 || navigationRows.rowAt(index) !== row ||
            navigationRawSource.at(index).timestamp !== 1700000000000 + id ||
            lines.get(row).translateToString(true) !== text) throw Error('Incorrect restored row ' + id);
      }
      if (!lines.get(201).isWrapped || lines.get(201).translateToString(true) !== 'xxx')
        throw Error('Incorrect wrapped continuation');
    });
    await page.evaluate(() => {
      window.serialMonitorSetScrollback(1_000_000);
      window.serialMonitorShowRestoreOverlay('Restoring log view...', '1,000,000 lines');
      window.serialMonitorBeginReplaceLog();
    });
    const started = performance.now();
    const pendingLive = [];
    for (let batch = 0; batch < 500; batch++) {
      const text = Array.from({ length: 2000 }, (_, i) => {
        const id = batch * 2000 + i;
        return `\x1b]777;${id + 1},${1700000000000 + id}\x07packet ${id} 한글 \x1b[31mRED\x1b[0m temperature=25.3\r\n`;
      }).join('');
      assert.ok(text.length <= 256 * 1024);
      // New input accepted while the host holds its append gate. It must be
      // appended after the snapshot, not used to request another full redraw.
      pendingLive.push(`live ${batch}\r\n`);
      const ack = await page.evaluate(({ text, id }) => new Promise(resolve => {
        window.recoveryAcks.set(id, resolve);
        if (!window.serialMonitorQueueReplaceChunk(text) || !window.serialMonitorCommitReplaceLog(false, id)) {
          throw new Error('replacement rejected');
        }
      }), { text, id: batch + 1 });
      assert.equal(ack.success, true);
    }
    const restoreSeconds = (performance.now() - started) / 1000;
    await page.evaluate(async text => {
      await new Promise(resolve => {
        window.recoveryAcks.set(1001, resolve);
        window.serialMonitorAppendLog(text, true, 1001);
      });
      window.serialMonitorHideRestoreOverlay();
      terminal.scrollToBottom();
      await new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)));
    }, pendingLive.join(''));
    const result = await page.evaluate(() => ({
      last: terminal.buffer.active.getLine(terminal.buffer.active.length - 2).translateToString(true),
      queue: window.serialMonitorGetAppendQueueState(),
      count: terminal.buffer.active.length,
      metadata: getParsedLogLineIdCount(),
      retainedChunkReferences: replaceQueue.filter(Boolean).length + appendQueue.filter(Boolean).length
    }));
    assert.equal(result.last, 'live 499');
    assert.equal(result.queue.queueLength, 0);
    assert.equal(result.queue.writing, false);
    assert.equal(result.retainedChunkReferences, 0);
    assert.equal(result.metadata, 1_000_000);
    await checkPanelResize(page);
    assert.deepEqual(errors, []);
    console.log(JSON.stringify({ restoreSeconds, ...result, errors }, null, 2));
  } finally {
    await browser.close();
  }
})().catch(error => { console.error(error); process.exitCode = 1; });

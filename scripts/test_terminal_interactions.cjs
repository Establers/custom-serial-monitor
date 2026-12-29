// Run in isolated Edge. Use --baseline for measurements against the previous page.
const assert = require('node:assert/strict');
const path = require('node:path');
const { pathToFileURL } = require('node:url');
const { chromium } = require('playwright');

(async () => {
  const browser = await chromium.launch({ channel: 'msedge', headless: true });
  try {
    const page = await browser.newPage({ viewport: { width: 1400, height: 850 } });
    const errors = [];
    page.on('pageerror', error => errors.push(error.message));
    await page.addInitScript(() => {
      window.chrome ??= {};
      const bridge = window.chrome.webview = new EventTarget();
      bridge.postMessage = message => {
        if (message.type === 'copySelection') window.copied = message.text;
        if (message.type === 'xtermHistoryError' || message.type === 'navigationError') throw Error(message.error);
      };
    });
    await page.goto(pathToFileURL(path.resolve(__dirname, '../SerialMonitor.WinUI/Assets/xterm/index.html')).href);
    await page.waitForSelector('.xterm-screen');
    const result = await page.evaluate(async () => {
      const wait = () => new Promise(resolve => setTimeout(resolve, 5));
      const frame = () => new Promise(resolve => requestAnimationFrame(resolve));
      const idle = () => !window.serialMonitorGetAppendQueueState().writing &&
        !window.serialMonitorGetAppendQueueState().queueLength;
      const measure = async (run, done) => {
        const start = performance.now();
        let prev = start, gap = 0;
        run();
        const sync = performance.now() - start;
        do {
          await wait();
          const now = performance.now();
          gap = Math.max(gap, now - prev);
          prev = now;
          if (now - start > 20000) throw Error('Interaction timeout');
        } while (!done());
        return { sync, gap, elapsed: prev - start };
      };
      window.serialMonitorSetHexSelectionHintEnabled(false);
      window.serialMonitorSetAutoScrollEnabled(false);
      window.serialMonitorSetScrollback(300000);
      const row = id => 'data ' + String(id).padStart(6, '0') + ' ' + '0123456789'.repeat(7);
      const tagged = id => '\x1b]777;' + id + ',' + (1700000000000 + id) + '\x07' + row(id) + '\r\n';
      const append = text => new Promise(resolve => terminal.write(text, () => {
        onTerminalWriteParsed();
        resolve();
      }));
      for (let i = 0; i < 100000; i += 1000) {
        await append(Array.from({ length: 1000 }, (_, n) => tagged(i + n + 1)).join(''));
      }
      compactScrollback.compact(Infinity, Infinity);
      const b = terminal.buffer.active;
      const lines = terminal._core._bufferService.buffer.lines;
      const getLine = b.getLine.bind(b);
      let reads = 0;
      b.getLine = (...args) => { reads++; return getLine(...args); };
      let scrolled = 0, packed = 0, deltaMs = 0, searchMs = 0, deltaReads = 0, searchReads = 0;
      for (let step = 0; step < 20; step++) {
        const y = 2000 + step * 2000;
        terminal.scrollToLine(y);
        await append(tagged(100001 + step));
        await frame();
        await frame();
        if (b.viewportY === y && getLine(y).translateToString(true) === row(y + 1)) scrolled++;
        if (lines.get(y + 1)._packedCells) packed++;
        reads = 0;
        const start = performance.now();
        const delta = getSelectionDeltaMilliseconds({ start: { x: 1, y }, end: { x: 3, y: y + 12 } });
        deltaMs += performance.now() - start;
        if (delta !== 12) throw Error('Wrong drag time ' + delta);
        deltaReads += reads;
        invalidateLogicalLineStartRows();
        reads = 0;
        const time = performance.now();
        const hit = window.serialMonitorSearch({ text: 'data', targetLineId: String(y + 6),
          targetPayloadStart: 0, targetPayloadOffset: 0, matchLength: 4,
          tabsBeforeMatch: 0, tabsBeforeMatchEnd: 0, expectedText: 'data' });
        searchMs += performance.now() - time;
        searchReads += reads;
        if (!hit.found || terminal.getSelectionPosition()?.start.y !== y + 5) throw Error('Wrong search target');
      }
      b.getLine = getLine;
      terminal.scrollToBottom();
      terminal.selectAll();
      const expected = terminal.getSelection();
      const copy = await measure(() => {
        if (!copySelectedText('benchmark')) throw Error('Copy rejected');
        window.serialMonitorAppendLog(tagged(100021), true, 1);
      }, () => window.copied != null && idle());
      const exactCopy = expected === window.copied;
      terminal.clearSelection();
      const cell = terminal._core._renderService.dimensions.device.cell.width / devicePixelRatio;
      terminalElement.style.width = Math.ceil(cell * 60) + 'px';
      const resize = await measure(() => {
        window.serialMonitorFit();
        window.serialMonitorAppendLog(tagged(100022), true, 2);
      }, () => terminal.cols === 60 && !navigationRows.isBusy() && idle());
      for (const id of [1, 2001, 99999, 100020, 100021, 100022]) {
        const range = navigationRows.rowsById(String(id));
        let text = '';
        for (let r = range.start; r < range.end; r++)
          text += b.getLine(r).translateToString(!b.getLine(r + 1)?.isWrapped);
        if (text !== row(id)) throw Error('Reflow changed row ' + id + ' to ' + JSON.stringify(text));
      }
      return { scrolled, packed, deltaReads, deltaMs, searchReads, searchMs, exactCopy, copy, resize,
        width: terminal.cols, records: parsedLogLineIdCount };
    });
    console.log(JSON.stringify(result));
    assert.deepEqual(errors, []);
    assert.equal(result.records, 100022);
    assert.equal(result.scrolled, 20);
    assert.equal(result.exactCopy, true);
    if (!process.argv.includes('--baseline')) {
      assert.equal(result.packed, 20);
      assert.ok(result.deltaReads < 100 && result.searchReads < 1000);
      assert.ok(result.copy.sync < 200 && result.resize.sync < 200);
    }
  } finally { await browser.close(); }
})().catch(error => { console.error(error); process.exitCode = 1; });

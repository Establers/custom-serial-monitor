// Requires Playwright via NODE_PATH. Uses an isolated headless Edge process.
const assert = require('node:assert/strict');
const path = require('node:path');
const { chromium } = require('playwright');

(async () => {
  const browser = await chromium.launch({ channel: 'msedge', headless: true });
  try {
    const page = await browser.newPage({ viewport: { width: 1200, height: 800 } });
    const errors = [];
    page.on('pageerror', error => errors.push(error.message));
    page.on('console', message => { if (message.type() === 'error') errors.push(message.text()); });
    // Match WebView's virtual host so bundled fonts use the same origin.
    const assets = path.resolve(__dirname, '../SerialMonitor.WinUI/Assets/xterm');
    await page.route('https://serialmonitor.local/**', route => route.fulfill({
      path: path.join(assets, new URL(route.request().url()).pathname.slice(1))
    }));
    await page.route('https://serialmonitor-loading.local/log_restore.png', route => route.fulfill({
      path: path.resolve(assets, '../Loading/log_restore.png')
    }));
    await page.goto('https://serialmonitor.local/index.html');
    await page.waitForSelector('.xterm-screen');
    await page.waitForTimeout(500);
    const result = await page.evaluate(async () => {
      const delay = ms => new Promise(resolve => setTimeout(resolve, ms));
      const drain = async () => {
        for (let i = 0; i < 2000; i++) {
          const queue = window.serialMonitorGetAppendQueueState();
          if (!queue.writing && !queue.queueLength) return;
          await delay(5);
        }
        throw new Error('Terminal append queue did not drain');
      };
      window.serialMonitorSetScrollback(100_000);
      for (let batch = 0; batch < 30; batch++) {
        const text = Array.from({ length: 1000 }, (_, i) => {
          const id = batch * 1000 + i + 1;
          return `\x1b]777;${id},${1700000000000 + id}\x07packet ${id} 한글\r\n`;
        }).join('');
        window.serialMonitorAppendLog(text, true, batch + 1);
        await drain();
      }
      compactScrollback.compact(Infinity, Infinity);
      // A wheel step can arrive after a live row fit but before xterm paints.
      // It must start at the newly fitted bottom, even after a previous scroll.
      terminal.scrollLines(-2);
      terminal.scrollToBottom();
      terminalElement.style.height = '540px';
      window.serialMonitorFit(true);
      terminal.scrollLines(-1);
      const stepBeforePaint = terminal.buffer.active.baseY - terminal.buffer.active.viewportY;
      window.serialMonitorScrollToBottom();
      terminalElement.style.height = '';
      window.serialMonitorFit(true);
      const initialRows = terminal.rows;
      const initialColumns = terminal.cols;
      let fits = 0, lastCols = initialColumns;
      // The native fit and sliced history reflow both commit via terminal.resize.
      // Count actual width changes, excluding independent height samples.
      terminal.onResize(({ cols }) => {
        if (cols !== lastCols) fits++;
        lastCols = cols;
      });
      const lines = terminal._core._bufferService.buffers.normal.lines;
      const storage = lines._array;
      const liveRows = [];
      for (let i = 0; i < 24; i++) {
        terminalElement.style.height = `${300 + i * 16}px`;
        window.dispatchEvent(new Event('resize'));
        await delay(16);
        liveRows.push(terminal.rows);
      }
      const heightDuringDrag = {
        initialRows, initialColumns, liveRows, rows: terminal.rows, columns: terminal.cols,
        reusedStorage: lines._array === storage,
        expectedRows: fitAddon.proposeDimensions().rows,
        atEnd: terminal.buffer.active.viewportY === terminal.buffer.active.baseY
      };
      // Change both axes before the last height update can run. No pending
      // height update may start a width reflow during the side drag.
      terminalElement.style.height = '';
      window.dispatchEvent(new Event('resize'));
      fits = 0;
      const start = performance.now();
      for (let i = 0; i < 90; i++) {
        terminalElement.style.width = `${[900, 500, 350][i % 3]}px`;
        window.dispatchEvent(new Event('resize'));
        window.serialMonitorRequestFit();
        const id = 30001 + i;
        window.serialMonitorAppendLog(`\x1b]777;${id},${1700000000000 + id}\x07packet ${id} 한글\r\n`, true, 31 + i);
        await delay(20);
      }
      const fitsDuringDrag = fits;
      await drain();
      const deadline = performance.now() + 5000;
      while (terminal.cols !== fitAddon.proposeDimensions().cols || navigationRows.isBusy()) {
        if (performance.now() >= deadline) throw Error('Final width did not settle');
        await delay(10);
      }
      await delay(150);
      const buffer = terminal.buffer.active;
      return {
        stepBeforePaint, heightDuringDrag, fitsDuringDrag, fits, elapsedMs: Math.round(performance.now() - start),
        columns: terminal.cols, expectedColumns: fitAddon.proposeDimensions().cols,
        first: buffer.getLine(0).translateToString(true),
        last: buffer.getLine(buffer.length - 2).translateToString(true),
        queue: window.serialMonitorGetAppendQueueState()
      };
    });
    assert.equal(result.stepBeforePaint, 1, 'A wheel input before the next frame must move only one row');
    const h = result.heightDuringDrag;
    assert.ok(new Set(h.liveRows).size > 2, 'Rows should follow a continuous height drag before release');
    assert.equal(h.columns, h.initialColumns);
    assert.equal(h.reusedStorage, true, 'A height drag must not repeatedly allocate a large linear history array');
    assert.ok(h.rows < h.initialRows && Math.abs(h.rows - h.expectedRows) <= 3, 'Live rows should track the viewport');
    assert.equal(h.atEnd, true, 'A vertical drag keeps the latest log visible');
    assert.equal(result.fitsDuringDrag, 0, 'Continuous docking sizes should not repeatedly reflow history');
    assert.equal(result.fits, 1, 'Only the settled viewport should be fitted');
    assert.equal(result.columns, result.expectedColumns);
    assert.equal(result.first, 'packet 1 한글');
    assert.equal(result.last, 'packet 30090 한글');
    assert.equal(result.queue.queueLength, 0);
    assert.equal(result.queue.writing, false);
    const cleanup = await page.evaluate(() => {
      const disposed = [];
      for (const [name, component] of Object.entries({ directSearch, compactScrollback, lineHighlighting, navigationRows })) {
        const dispose = component.dispose.bind(component);
        component.dispose = () => { disposed.push(name); dispose(); };
      }
      window.dispatchEvent(new PageTransitionEvent('pagehide', { persisted: true }));
      const cached = disposed.slice();
      window.dispatchEvent(new PageTransitionEvent('pagehide', { persisted: false }));
      return { cached, disposed };
    });
    assert.deepEqual(cleanup.cached, [], 'A cached terminal keeps its subscriptions');
    assert.deepEqual(cleanup.disposed.sort(), ['compactScrollback', 'directSearch', 'lineHighlighting', 'navigationRows']);
    assert.deepEqual(errors, []);
    console.log(JSON.stringify(result, null, 2));
  } finally { await browser.close(); }
})().catch(error => { console.error(error); process.exitCode = 1; });

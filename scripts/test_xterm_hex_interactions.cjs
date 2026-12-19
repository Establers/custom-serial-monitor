// Isolated headless Edge regression/performance probe; no user browser profile.
// NODE_PATH may point to the bundled runtime's node_modules.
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
    await page.goto(pathToFileURL(path.resolve(__dirname, '../SerialMonitor.WinUI/Assets/xterm/index.html')).href);
    await page.waitForSelector('.xterm-screen');
    const result = await page.evaluate(async nativeControl => {
      const count = 100_000;
      const payload = Array.from({ length: 32 }, (_, i) => i.toString(16).padStart(2, '0').toUpperCase()).join(' ');
      window.serialMonitorSetScrollback(400_000);
      window.serialMonitorSetHexSelectionHintEnabled(true);
      for (let batch = 0; batch < count / 1000; batch++) {
        const text = Array.from({ length: 1000 }, (_, i) => {
          const id = batch * 1000 + i;
          return `\x1b]777;${id + 1},${1700000000000 + id}\x07RX < ${payload}\r\n`;
        }).join('');
        await new Promise(resolve => terminal.write(text, resolve));
        onTerminalWriteParsed();
      }
      function measure(fn) {
        const start = performance.now();
        const value = fn();
        return { ms: performance.now() - start, value };
      }
      const smallPosition = { start: { x: 0, y: 0 }, end: { x: 1, y: 1 } };
      invalidateLogicalLineStartRows();
      const coldDelta = measure(() => getSelectionDeltaMilliseconds(smallPosition));
      const cachedDelta = measure(() => getSelectionDeltaMilliseconds(smallPosition));
      terminal.selectAll();
      const selection = measure(() => terminal.getSelection());
      const bytes = measure(() => countHexBytesInSelection(selection.value));
      // Exercise the production fit path, including work between JS turns.
      const cell = terminal._core._renderService.dimensions.device.cell.width / devicePixelRatio;
      terminalElement.style.width = Math.ceil(cell * 60) + 'px';
      if (fitAddon.proposeDimensions().cols !== 60) throw new Error('Unexpected test dimensions');
      const start = performance.now();
      let last = start, longestGapMs = 0, ticks = 0;
      if (nativeControl) terminal.resize(60, terminal.rows);
      else window.serialMonitorFit();
      do {
        await new Promise(resolve => setTimeout(resolve, 5));
        const now = performance.now();
        longestGapMs = Math.max(longestGapMs, now - last);
        last = now;
        ticks++;
        if (now - start > 10000) throw new Error('Width change did not complete');
      } while (terminal.cols !== 60 || navigationRows.isBusy());
      const resizeMs = last - start;
      const stillSelected = terminal.hasSelection() && terminal.getSelection() === selection.value;
      invalidateLogicalLineStartRows();
      const starts = getLogicalLineStartRows();
      const afterDelta = getSelectionDeltaMilliseconds({
        start: { x: 0, y: starts[0] }, end: { x: 1, y: starts[1] }
      });
      const afterBytes = countHexBytesInSelection(terminal.getSelection());
      // Force a second fit while real append batches keep arriving. Check
      // that writes finish before the width switches, not only afterwards.
      const live = [];
      if (!nativeControl) {
        for (const cols of [140, 60]) {
          terminalElement.style.width = Math.ceil(cell * cols) + 'px';
          // WinUI wraps the TX toolbar in a narrow column, changing both axes.
          terminalElement.style.height = cols === 60 ? '740px' : '810px';
          const started = performance.now();
          let previous = started, maxGap = 0, inFlightWrites = 0;
          const firstId = count + live.length * 40 + 1;
          window.serialMonitorFit();
          let sent = 0;
          do {
            if (sent < 40) {
              const id = firstId + sent++;
              window.serialMonitorAppendLog(`\x1b]777;${id},${1700000000000 + id}\x07RX < AA ${sent.toString(16).padStart(2, '0')}\r\n`, true, id);
            }
            await new Promise(resolve => setTimeout(resolve, 5));
            const now = performance.now();
            maxGap = Math.max(maxGap, now - previous);
            previous = now;
            if (terminal.cols !== cols && parsedLogLineIdCount >= firstId) inFlightWrites++;
            if (now - started > 10000) throw new Error('Live width change did not drain');
          } while (terminal.cols !== cols || navigationRows.isBusy() || sent < 40 ||
                   window.serialMonitorGetAppendQueueState().writing || window.serialMonitorGetAppendQueueState().queueLength);
          const range = window.serialMonitorGetNavigationState();
          const b = terminal.buffer.active;
          const ordered = Array.from({ length: sent }, (_, n) => {
            const row = navigationRows.rowsById(String(firstId + n));
            return row && b.getLine(row.start).translateToString(true) === 'RX < AA ' + (n + 1).toString(16).padStart(2, '0');
          }).every(Boolean);
          live.push({ cols, maxGap, inFlightWrites, ordered, count: range.count,
            follows: b.viewportY === b.baseY, selected: terminal.hasSelection() });
        }
      }
      // A large HEX packet must preserve byte count across wrapped rows.
      terminal.reset();
      resetParsedLogLineIds();
      invalidateLogicalLineStartRows();
      const largePayload = Array(65536).fill('AB').join(' ');
      await new Promise(resolve => terminal.write(`\x1b]777;1,1700000000000\x07RX < ${largePayload}\r\n`, resolve));
      onTerminalWriteParsed();
      terminal.selectAll();
      const largeSelection = measure(() => countHexBytesInSelection(terminal.getSelection()));
      return {
        coldDelta, cachedDelta, selectionMs: selection.ms,
        selectionChars: selection.value.length, bytes, resizeMs, longestGapMs, ticks, stillSelected,
        logicalLinesAfterResize: starts.length, afterDelta, afterBytes, largeSelection, live, nativeControl
      };
    }, process.argv.includes('--native'));
    assert.equal(result.coldDelta.value, 1);
    assert.equal(result.cachedDelta.value, 1);
    assert.equal(result.bytes.value, 3_200_000);
    assert.equal(result.logicalLinesAfterResize, 100_000);
    assert.equal(result.afterDelta, 1);
    assert.equal(result.afterBytes, 3_200_000);
    assert.equal(result.stillSelected, true, 'The original selection must survive reflow');
    if (!result.nativeControl) {
      assert.ok(result.longestGapMs < 250, `WebView was blocked for ${result.longestGapMs} ms`);
      for (const [i, pass] of result.live.entries()) {
        assert.equal(pass.count, 100000 + 40 * (i + 1));
        assert.ok(pass.inFlightWrites > 0 && pass.maxGap < 250, JSON.stringify(pass));
        assert.ok(pass.follows && pass.ordered && pass.selected, JSON.stringify(pass));
      }
    }
    assert.equal(result.largeSelection.value, 65536);
    assert.deepEqual(errors, []);
    console.log(JSON.stringify({ ...result, errors }, null, 2));
  } finally {
    await browser.close();
  }
})().catch(error => { console.error(error); process.exitCode = 1; });

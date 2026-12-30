// Isolated Edge with the bundled xterm. No system clipboard or serial device.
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
      bridge.postMessage = message => { bridge[message.type] = message; };
    });
    await page.goto(pathToFileURL(path.resolve(__dirname, '../SerialMonitor.WinUI/Assets/xterm/index.html')).href);
    await page.waitForSelector('.xterm-screen');
    const baseline = process.argv.includes('--baseline');
    const result = await page.evaluate(async ({ colored, baseline }) => {
      const bridge = window.chrome.webview;
      const payload = Array.from({ length: 32 }, (_, i) => i.toString(16).toUpperCase().padStart(2, '0')).join(' ');
      const count = 100000;
      const wait = ms => new Promise(resolve => setTimeout(resolve, ms));
      const write = text => new Promise(resolve => terminal.write(text, () => { onTerminalWriteParsed(); resolve(); }));
      async function measure(start, done) {
        const begin = performance.now();
        let last = begin, maxGap = 0, ticks = 0;
        start();
        const initial = performance.now() - begin;
        do {
          await wait(5);
          const now = performance.now();
          maxGap = Math.max(maxGap, now - last);
          last = now;
          ticks++;
          if (now - begin > 20000) throw new Error('Action did not complete');
        } while (!done());
        return { initial, maxGap, ticks, total: last - begin };
      }
      window.serialMonitorSetScrollback(400000);
      window.serialMonitorSetHexSelectionHintEnabled(true);
      const packet = (colored ? '\x1b[31m' : '') + 'RX < ' + payload + (colored ? '\x1b[0m' : '');
      for (let batch = 0; batch < count; batch += 1000) {
        await write(Array.from({ length: 1000 }, (_, i) =>
          '\x1b]777;' + (batch + i + 1) + ',' + (1700000000000 + batch + i) + '\x07' + packet + '\r\n').join(''));
      }
      await wait(100);
      terminal.selectAll();
      const reference = terminal.getSelection();
      const native = terminal.getSelection.bind(terminal);
      let materializations = 0;
      terminal.getSelection = () => { materializations++; return native(); };
      selectionPointerX = 215;
      selectionPointerY = 150;
      const hint = () => updateHexSelectionHint(true);
      const counted = n => hexSelectionHint.textContent.startsWith(n + ' B') ||
        baseline && hexSelectionHint.textContent.startsWith('Len: ' + n + '\n');
      const ready = () => counted(3200000);
      const selection = await measure(hint, ready);
      const label = hexSelectionHint.innerText;
      const copy = await measure(() => copySelectedText('probe'), () => !!bridge.copySelection);
      const correct = bridge.copySelection.text === reference;
      bridge.copySelection = null;
      const menu = () => document.querySelector('.xterm-screen').dispatchEvent(
        new MouseEvent('contextmenu', { bubbles: true, cancelable: true, clientX: 80, clientY: 80 }));
      const open = await measure(menu, () => !!bridge.contextMenuRequested);
      const { id, hasSelection } = bridge.contextMenuRequested;
      // A native menu must act on the opening selection even after RX and a new selection.
      terminal.select(0, 0, 2);
      await write('\x1b]777;100001,1700000100000\x07RX < 12 34\r\n');
      const action = await measure(() => bridge.dispatchEvent(new MessageEvent('message', {
        data: { type: 'contextMenuResult', id, action: 'copy' }
      })), () => !!bridge.contextMenuAction);
      const preserved = bridge.contextMenuAction.selectedText === reference;
      bridge.contextMenuAction = null;
      // An older, unfinished count cannot overwrite a later short selection.
      terminal.selectAll();
      hint();
      terminal.select(5, 0, 5);
      hint();
      await wait(100);
      const newest = hexSelectionHint.textContent;
      terminal.getSelection = native;
      terminal.selectAll();
      const beforeResize = native();
      const cell = terminal._core._renderService.dimensions.device.cell.width / devicePixelRatio;
      terminalElement.style.width = Math.ceil(cell * 60) + 'px';
      const target = fitAddon.proposeDimensions().cols;
      const resize = await measure(() => window.serialMonitorFit(),
        () => terminal.cols === target && !navigationRows.isBusy());
      const rewrapped = native() === beforeResize;
      hexSelectionHint.textContent = '';
      const wrapped = await measure(hint, () => counted(3200002));
      const wrappedLabel = hexSelectionHint.innerText;
      const painted = Array.from(document.querySelectorAll('.xterm-selection > div'))
        .some(node => node.offsetHeight > 0 && node.offsetWidth > 0);
      return { selection, label, copy, correct, open, hasSelection, action, preserved,
        newest, target, resize, rewrapped, painted, wrapped, wrappedLabel, materializations };
    }, { colored: process.argv.includes('--color'), baseline });
    console.log(JSON.stringify(result, null, 2));
    assert.deepEqual(errors, []);
    const oldHint = baseline && result.label.startsWith('Len:');
    const timing = (value, size, duration) => {
      if (oldHint) return assert.equal(value, 'Len: ' + size + '\nΔt: ' + duration);
      const separator = baseline && value.includes(' · ') ? ' · ' : ' ';
      assert.equal(value.replace(/\s+/g, ' '), size + ' B' + separator + 'Δt ' + duration);
    };
    timing(result.label, 3200000, '1m 39.999s');
    assert.ok(result.correct && result.preserved && result.hasSelection);
    assert.equal(result.newest, oldHint ? 'Len: 2\nΔt: 0ms' : '2 B');
    assert.equal(result.target, 60);
    assert.ok(result.rewrapped);
    timing(result.wrappedLabel, 3200002, '1m 40.000s');
    if (!baseline) {
      assert.ok(result.painted, 'Selected rows must still be painted after narrowing');
      assert.equal(result.materializations, 1, 'Only the short selection needs synchronous getSelection');
      for (const key of ['selection', 'copy', 'open', 'action', 'resize', 'wrapped']) {
        assert.ok(result[key].maxGap < 250, key + ' blocked the event loop');
      }
    }
    if (process.argv.includes('--capture')) {
      await page.screenshot({ path: path.resolve('../hex-selection.png'), clip: { x: 0, y: 90, width: 430, height: 165 } });
    }
  } finally { await browser.close(); }
})().catch(error => { console.error(error); process.exitCode = 1; });

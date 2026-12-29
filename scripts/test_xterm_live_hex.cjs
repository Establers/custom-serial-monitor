// Run against the packaged page in isolated Edge. Pass --baseline only when
// comparing with a build that predates bounded parser writes.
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
      window.acks = [];
      window.chrome ??= {};
      window.chrome.webview = { postMessage(message) {
        if (message.type === 'xtermAppendCompleted') window.acks.push(message);
        if (message.type === 'xtermHistoryError') throw Error(message.error);
      } };
    });
    await page.goto(pathToFileURL(path.resolve(__dirname, '../SerialMonitor.WinUI/Assets/xterm/index.html')).href);
    await page.waitForSelector('.xterm-screen');
    const results = await page.evaluate(async () => {
      window.serialMonitorSetScrollback(100000);
      window.serialMonitorSetHexSelectionHintEnabled(true);
      const input = terminal._core._inputHandler;
      const parse = input.parse.bind(input);
      const write = terminal.write.bind(terminal);
      let peak, maxChars, calls;
      input.parse = (...args) => {
        const at = performance.now();
        try { return parse(...args); }
        finally { peak = Math.max(peak, performance.now() - at); }
      };
      terminal.write = (s, cb) => {
        maxChars = Math.max(maxChars, s.length);
        calls++;
        write(s, cb);
      };
      const pattern = Array.from({ length: 256 }, (_, i) => i.toString(16).padStart(2, '0').toUpperCase()).join(' ');
      const runs = [];
      for (const bytes of [4096, 65536, 262144, 1048576, 65536, 262144, 1048576]) {
        window.serialMonitorClear();
        window.acks.length = 0;
        peak = maxChars = calls = 0;
        const payload = Array(bytes / 256).fill(pattern).join(' ');
        const start = performance.now();
        window.serialMonitorAppendLog('\x1b]777;1,1000\x07RX < ' + payload + '\r\n', true, 1);
        window.serialMonitorAppendLog('\x1b]777;2,1001\x07NEXT\r\n', true, 2);
        while (window.acks.length < 2) {
          if (performance.now() - start > 10000) throw Error('Live write timeout');
          await new Promise(resolve => setTimeout(resolve, 2));
        }
        const elapsed = performance.now() - start;
        const range = navigationRows.rowsById('1');
        const next = navigationRows.rowsById('2');
        let text = '';
        for (let row = range.start; row < range.end; row++) {
          text += terminal.buffer.active.getLine(row).translateToString(row === range.end - 1);
        }
        runs.push({ bytes, peak, elapsed, maxChars, calls, exact: text === 'RX < ' + payload &&
          terminal.buffer.active.getLine(next.start).translateToString(true) === 'NEXT' &&
          parsedLogLineIdCount === 2 && next.start === range.end,
          acks: window.acks.map(m => [m.requestId, m.success]) });
      }
      return runs;
    });
    for (const run of results) {
      assert.equal(run.exact, true, JSON.stringify(run));
      assert.deepEqual(run.acks, [[1, true], [2, true]]);
      if (!process.argv.includes('--baseline')) assert.ok(run.maxChars <= 65536);
    }
    assert.deepEqual(errors, []);
    console.log(JSON.stringify(results));
  } finally { await browser.close(); }
})().catch(error => { console.error(error); process.exitCode = 1; });

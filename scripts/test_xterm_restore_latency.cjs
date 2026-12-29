// Use --baseline for a page that still sends the entire first chunk to xterm.
const assert = require('node:assert/strict');
const { chromium } = require('playwright');
const path = require('node:path');
const { pathToFileURL } = require('node:url');

(async () => {
  const browser = await chromium.launch({ channel: 'msedge', headless: true });
  try {
    const page = await browser.newPage({ viewport: { width: 1200, height: 740 } });
    const errors = [];
    page.on('pageerror', error => errors.push(error.message));
    await page.addInitScript(() => {
      window.chrome ??= {};
      const host = window.chrome.webview = new EventTarget();
      host.postMessage = message => {
        if (message.type === 'xtermAppendCompleted') window.acknowledge(message);
        else if (message.error) throw Error(message.error);
      };
    });
    await page.goto(pathToFileURL(path.join(__dirname, '../SerialMonitor.WinUI/Assets/xterm/index.html')).href);
    await page.waitForSelector('.xterm-screen');
    const results = await page.evaluate(async () => {
      const runs = [];
      const native = terminal.write.bind(terminal);
      let first, written, id = 0;
      terminal.write = (text, done) => {
        first ??= text.length;
        written += text.length;
        return native(text, done);
      };
      const body = i => '[12:00:00.000] RX < ' + String(i).padStart(6,'0') +
        (i%17 === 0 ? ' WARN mock threshold reached' : ' INFO mock serial sample');
      for (const count of [5000, 20000, 100000]) {
        window.serialMonitorSetScrollback(count);
        const chunks = [];
        let text = '';
        for (let i = 1; i <= count; i++) {
          const payload = i%17 ? body(i) : '\x1b[33m' + body(i) + '\x1b[0m';
          const row = '\x1b]777;' + i + ',' + (1700000000000 + i) + '\x07' + payload + '\r\n';
          if (text.length + row.length + 64 > 262144) { chunks.push(text); text = ''; }
          text += row;
        }
        if (text) chunks.push(text);
        for (let run = 0; run < 6; run++) {
          first = undefined;
          written = 0;
          await new Promise(resolve => requestAnimationFrame(resolve));
          const started = performance.now();
          window.serialMonitorBeginReplaceLog(id);
          let firstMs;
          for (const chunk of chunks) {
            await new Promise((resolve, reject) => {
              const timer = setTimeout(() => reject(Error('No parser acknowledgement')), 10000);
              window.acknowledge = m => {
                clearTimeout(timer);
                if (!m.success || m.requestId !== id) reject(Error('Unexpected acknowledgement'));
                else resolve();
              };
              window.serialMonitorQueueReplaceChunk(chunk);
              if (!window.serialMonitorCommitReplaceLog(false, ++id)) reject(Error('Write refused'));
            });
            firstMs ??= performance.now() - started;
          }
          const total = performance.now() - started;
          const b = terminal.buffer.active;
          if (parsedLogLineIdCount !== count || b.length !== count+1 || b.cursorX !== 0 ||
              b.cursorY !== terminal.rows-1 || b.baseY !== b.viewportY) throw Error('Incorrect terminal position');
          for (let i = 1; i <= count; i++) {
            if (b.getLine(i-1).translateToString(true) !== body(i) ||
                parsedLogLineIds[i-1] !== String(i) || parsedLogLineTimestamps[i-1] !== 1700000000000+i ||
                navigationRows.rowAt(i-1) !== i-1) throw Error('Incorrect restored row ' + i);
          }
          if (run > 0) runs.push({count,first,written,firstMs,total});
        }
      }
      return runs;
    });
    for (const count of [5000, 20000, 100000]) {
      const group = results.filter(r => r.count === count);
      const median = key => Number(group.map(r => r[key]).sort((a,b) => a-b)[2].toFixed(2));
      console.log(JSON.stringify({ count, first: median('first'), written: median('written'),
        firstMs: median('firstMs'), totalMs: median('total') }));
      if (!process.argv.includes('--baseline'))
        assert.ok(group.every(r => r.first < 8192), 'First chunk left too much offscreen text in the parser');
    }
    assert.deepEqual(errors, []);
  } finally { await browser.close(); }
})().catch(error => { console.error(error); process.exitCode = 1; });

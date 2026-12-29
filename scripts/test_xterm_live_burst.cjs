// Isolated Edge comparison. Optional arguments select the page and a sample screenshot.
const assert = require('node:assert/strict');
const path = require('node:path');
const { pathToFileURL } = require('node:url');
const { chromium } = require('playwright');

(async () => {
  const browser = await chromium.launch({ channel: 'msedge', headless: true });
  try {
    const page = await browser.newPage({ viewport: { width: 1100, height: 520 } });
    const errors = [];
    page.on('pageerror', error => errors.push(error.message));
    await page.addInitScript(() => {
      window.chrome ??= {};
      window.chrome.webview = new EventTarget();
      window.chrome.webview.postMessage = message => {
        if (message.type === 'xtermAppendCompleted') window.onAck(message);
        else if (message.error) throw Error(String(message.error));
      };
    });
    const html = process.argv[2] || path.join(__dirname, '../SerialMonitor.WinUI/Assets/xterm/index.html');
    await page.goto(pathToFileURL(html).href);
    await page.waitForSelector('.xterm-screen');
    const data = await page.evaluate(async () => {
      window.serialMonitorSetScrollback(100000);
      const samples = [], waits = [];
      let started, posted, acked = 0, chars = 0;
      const consume = writeLogItem;
      writeLogItem = (item, done) => {
        started = performance.now();
        return consume(item, done);
      };
      const write = terminal.write.bind(terminal);
      terminal.write = (text, done) => {
        chars += text.length;
        return write(text, done);
      };
      const body = i => '[12:34:56.789] RX < ' + String(i).padStart(6, '0') +
        (i % 17 === 0 ? ' WARN mock threshold reached' : ' INFO mock serial sample');
      for (let id = 1; id <= 160; id++) {
        const text = Array.from({ length: 400 }, (_, j) => {
          const i = 400 * (id - 1) + j + 1;
          const msg = i % 17 === 0 ? '\x1b[33m' + body(i) + '\x1b[0m' : body(i);
          return '\x1b]777;' + i + ',' + (1700000000000 + i) + '\x07' + msg + '\r\n';
        }).join('');
        await new Promise((resolve, reject) => {
          const timer = setTimeout(() => reject(Error('Missing acknowledgement ' + id)), 5000);
          window.onAck = m => {
            const end = performance.now();
            clearTimeout(timer);
            if (!m.success || ++acked !== m.requestId || m.requestId !== id) return reject(Error('Unexpected acknowledgement'));
            if (id > 10) {
              samples.push(end - started);
              waits.push(end - posted);
            }
            resolve();
          };
          posted = performance.now();
          window.serialMonitorAppendLog(text, true, id);
        });
      }
      const b = terminal.buffer.active;
      if (parsedLogLineIdCount !== 64000 || b.length !== 64001) throw Error('Incorrect row count');
      for (let i = 1; i <= 64000; i++) {
        if (b.getLine(i-1).translateToString(true) !== body(i) ||
            parsedLogLineIds[i-1] !== String(i) || parsedLogLineTimestamps[i-1] !== 1700000000000+i)
          throw Error('Mismatch in burst at row ' + i);
      }
      function summary(values) {
        values.sort((a, b) => a-b);
        const percentile = p => Number(values[Math.ceil(values.length*p)-1].toFixed(2));
        return { p50: percentile(.5), p95: percentile(.95), max: percentile(1) };
      }
      return { acked, chars, writeToAck: summary(samples), postToAck: summary(waits) };
    });
    assert.equal(data.acked, 160);
    assert.deepEqual(errors, []);
    if (process.argv[3]) await page.screenshot({ path: process.argv[3] });
    console.log(JSON.stringify(data));
  } finally { await browser.close(); }
})().catch(error => { console.error(error); process.exitCode = 1; });

// Fixture text is exported by TerminalOutputBufferTests through the actual C#
// RX/decoder and log pipeline. Do not substitute terminal.write test strings.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { pathToFileURL } = require('node:url');
const { chromium } = require('playwright');

(async () => {
  const fixtures = JSON.parse(fs.readFileSync(process.env.SERIALMONITOR_TERMINAL_RX_FIXTURE, 'utf8'));
  const browser = await chromium.launch({ channel: 'msedge', headless: true });
  try {
    const page = await browser.newPage({ viewport: { width: 1000, height: 600 } });
    const errors = [];
    page.on('pageerror', error => errors.push(error.message));
    await page.addInitScript(() => {
      window.messages = [];
      window.chrome ??= {};
      window.chrome.webview = new EventTarget();
      window.chrome.webview.postMessage = message => window.messages.push(message);
      window.writeFromHost = data => window.chrome.webview.dispatchEvent(new MessageEvent('message', {
        data: { type: 'terminalWrite', sessionId: 0, replace: false, autoScroll: false, ...data }
      }));
    });
    await page.goto(pathToFileURL(path.resolve(__dirname, '../SerialMonitor.WinUI/Assets/xterm/index.html')).href);
    await page.waitForSelector('.xterm-screen');
    assert.equal(await page.evaluate(() => window.serialMonitorStartLogMessages(0)), true);
    let session = 10;
    let request = 100;
    for (const fixture of fixtures) {
      await page.evaluate(() => window.serialMonitorClear());
      await page.evaluate(id => window.serialMonitorSetDirectInput(true, id, false), ++session);
      for (const batch of fixture.Batches) {
        const requestId = ++request;
        await page.evaluate(data => window.writeFromHost(data), { text: batch, sessionId: session, autoScroll: true, requestId });
        await page.waitForFunction(id => window.messages.some(message => message.requestId === id && message.success), requestId);
      }
      const state = await page.evaluate(count => ({
        // A BS-space-BS erasure leaves an explicit space cell. Compare visible
        // text while checking the exact cursor coordinates separately.
        rows: Array.from({ length: count }, (_, index) => terminal.buffer.active.getLine(index).translateToString(true).trimEnd()),
        x: terminal.buffer.active.cursorX, y: terminal.buffer.active.cursorY
      }), fixture.Rows.length);
      assert.deepEqual(state, { rows: fixture.Rows, x: fixture.X, y: fixture.Y }, fixture.Name);
      assert.equal(await page.evaluate(id => window.serialMonitorAppendDirectOutput('stale', id - 1, false, 9990), session), false);
      assert.equal(await page.evaluate(() => window.serialMonitorAppendLog('formatted log must stay hidden', false, 9991)), false);
      await page.evaluate(id => window.serialMonitorSetDirectInput(false, id), session);
      const requestId = ++request;
      await page.evaluate(data => window.writeFromHost(data), { text: fixture.NormalLog, requestId });
      await page.waitForFunction(id => window.messages.some(message => message.requestId === id && message.success), requestId);
      const normal = await page.evaluate(() => Array.from({ length: terminal.buffer.active.cursorY + 1 },
        (_, index) => terminal.buffer.active.getLine(index).translateToString(true)).join('\n'));
      assert.ok(normal.includes('OFF'), 'OFF restores the retained normal log snapshot');
      if (fixture.Name === 'backspace') assert.ok(normal.includes('\\x08'));
      if (fixture.Name === 'cursor') assert.ok(normal.includes('\\x1B'));
    }
    assert.deepEqual(errors, []);
    console.log(`PASS: ${fixtures.length} C# RX scenarios render deletion, split ANSI, CR redraw, history and async prompt restoration; OFF logs and stale-session fencing preserved`);
  } finally { await browser.close(); }
})().catch(error => { console.error(error); process.exitCode = 1; });

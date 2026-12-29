// Isolated headless Edge; no native app, user browser profile or serial port.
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
    await page.addInitScript(() => {
      window.chrome ??= {};
      window.chrome.webview = new EventTarget();
      window.chrome.webview.postMessage = message => window.messages.push(message);
      window.messages = [];
    });
    await page.goto(pathToFileURL(path.resolve(__dirname, '../SerialMonitor.WinUI/Assets/xterm/index.html')).href);
    await page.waitForSelector('.xterm-screen');
    await page.mouse.click(1,1,{button:'right'});
    assert.equal(await page.evaluate(()=>messages.at(-1)?.type),'contextMenuRequested','Inset uses the same log menu');
    const result = await page.evaluate(async () => {
      const { messages } = window;
      await new Promise(resolve => terminal.write('original 한글 selection\r\nnew selection\r\n', resolve));
      terminal.select(0, 0, 12);
      const original = terminal.getSelection();
      function openMenu() {
        messages.length = 0;
        document.querySelector('.xterm-screen').dispatchEvent(new MouseEvent('contextmenu', {
          bubbles: true, cancelable: true, clientX: 100, clientY: 100
        }));
        return messages.find(message => message.type === 'contextMenuRequested');
      }
      function closeMenu(id, action) {
        messages.length = 0;
        window.chrome.webview.dispatchEvent(new MessageEvent('message', {
          data: { type: 'contextMenuResult', id, action }
        }));
        return messages.find(message => message.type === 'contextMenuAction');
      }
      const copied = [];
      for (const action of ['copy', 'searchSelected']) {
        terminal.select(0, 0, 12);
        const request = openMenu();
        // Native focus temporarily leaves the WebView. Retain the opening selection.
        window.dispatchEvent(new Event('blur'));
        terminal.select(0, 1, 3);
        copied.push(closeMenu(request.id, action));
      }
      terminal.clearSelection();
      const empty = openMenu();
      const cancelled = closeMenu(empty.id, null);
      const replayed = closeMenu(empty.id, 'copy');

      const largeSelection = 'AA '.repeat(1_000_000);
      const getSelection = terminal.getSelection;
      terminal.getSelection = () => largeSelection;
      const otherActions = [];
      for (const action of ['copyAllVisible', 'copySinceLastTx', 'copySinceLastMark', 'toggleAutoScroll', 'clear', 'quickMarker']) {
        const old = openMenu();
        const request = openMenu();
        if (closeMenu(old.id, 'copy')) throw Error('stale menu action');
        if (!request.hasSelection || JSON.stringify(request).length > 200) throw Error('unexpected selection payload');
        const message = closeMenu(request.id, action);
        otherActions.push({ action: message.action,
          hasSelectedText: Object.hasOwn(message, 'selectedText'), jsonChars: JSON.stringify(message).length });
      }
      terminal.getSelection = getSelection;
      return { original, copied, empty, cancelled, replayed, otherActions, autoScrollEnabled,
        retainedSelectionLength: contextMenu.selection.length };
    });
    assert.ok(result.original.includes('한글'));
    for (const [index, action] of ['copy', 'searchSelected'].entries()) {
      assert.equal(result.copied[index].action, action);
      assert.equal(result.copied[index].selectedText, result.original);
    }
    assert.equal(result.empty.hasSelection, false);
    assert.equal(result.cancelled, undefined);
    assert.equal(result.replayed, undefined);
    for (const message of result.otherActions) {
      assert.equal(message.hasSelectedText, false, message.action);
      assert.ok(message.jsonChars < 200, message.action);
    }
    assert.equal(result.autoScrollEnabled, false);
    assert.equal(result.retainedSelectionLength, 0);

    // A docked terminal delegates placement to WinUI in physical pixels.
    await page.setViewportSize({ width: 360, height: 150 });
    await page.locator('.xterm-screen').click({ button: 'right', position: { x: 315, y: 105 } });
    assert.ok(await page.evaluate(() => messages.some(m => m.type === 'contextMenuRequested' &&
      m.x >= 315 * devicePixelRatio && m.y >= 105 * devicePixelRatio)));
    assert.deepEqual(errors, []);
    console.log(JSON.stringify({ ...result, errors }, null, 2));
  } finally { await browser.close(); }
})().catch(error => { console.error(error); process.exitCode = 1; });

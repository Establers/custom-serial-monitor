// Exercise copy and selection races using only the application's bundled terminal.
const assert = require('node:assert/strict');
const path = require('node:path');
const { pathToFileURL } = require('node:url');
const { chromium } = require('playwright');

(async () => {
  const browser = await chromium.launch({ channel: 'msedge', headless: true });
  try {
    const page = await browser.newPage({ viewport: { width: 1030, height: 600 } });
    const errors = [];
    page.on('pageerror', error => errors.push(error.message));
    await page.addInitScript(() => {
      window.chrome ??= {};
      const bridge = window.chrome.webview = new EventTarget();
      bridge.sent = [];
      bridge.postMessage = message => bridge.sent.push(message);
    });
    await page.goto(pathToFileURL(path.resolve(__dirname, '../SerialMonitor.WinUI/Assets/xterm/index.html')).href);
    await page.waitForSelector('.xterm-screen');
    const checks = await page.evaluate(async () => {
      const checked = [];
      const check = (ok, name) => {
        if (!ok) throw Error(name);
        checked.push(name);
      };
      const tick = (ms = 5) => new Promise(resolve => setTimeout(resolve, ms));
      const write = text => new Promise(resolve => terminal.write(text, () => {
        onTerminalWriteParsed();
        resolve();
      }));
      const wait = async test => {
        const start = performance.now();
        while (!test()) {
          if (performance.now() - start > 5000) throw Error('Timed out: ' + test);
          await tick();
        }
      };
      window.serialMonitorSetScrollback(20000);
      window.serialMonitorSetHexSelectionHintEnabled(true);
      for (const [text, n] of [
        ['[12:13:14.123] RX < 00 01 ab FF', 4], ['13:14.123] TX > BE 00 0', 2],
        ['0 55 5', 1], ['TX > 00\u00a00A\tEE', 3], ['MARK > 00 01', 0], ['X < 11 22', 2],
        ['SYS 17 18', 0], ['00 FF 0X 12', 0], ['RX < AA 000 FE 1 Z 33', 3],
        ['[12:00:00.020] 11 22 33', 3], ['00\tAA  FF\r\nTX > 10 20', 5]
      ]) check(countHexBytesInSelection(text) === n, 'count ' + text);

      const samples = ['RX < 00 AA FF', 'TX > FE 12 99', '\x1b[31mRX < AA 00\x1b[0m',
        '한글 e\u0301 😀\u00a0\t', '01 BE FF', '[12:00:00] 01 02', 'RX < ' + '12 '.repeat(88)];
      await write(Array.from({ length: 4500 }, (_, i) => '\x1b]777;' + (i + 1) + ',' +
        (1700000000000 + i) + '\x07' + samples[i % samples.length] + '\r\n').join(''));
      compactScrollback.compact(Infinity, Infinity);
      const bridge = window.chrome.webview;
      const sent = type => bridge.sent.find(m => m.type === type);
      const service = terminal._core._selectionService;
      async function compare(name) {
        const expected = terminal.getSelection();
        const bytes = countHexBytesInSelection(expected);
        bridge.sent.length = 0;
        updateHexSelectionHint(true);
        check(copySelectedText(name), 'accepted ' + name);
        await wait(() => sent('copySelection') && !pendingHexCount);
        check(sent('copySelection').text === expected, 'exact copy ' + name);
        check(hexSelectionHint.textContent.startsWith('Len: ' + bytes + '\n'), 'length ' + name);
      }
      terminal.selectAll();
      await compare('mixed text and colors');
      terminal.select(6, 0, terminal.cols * 3200 + 3);
      await compare('partial selection');
      service._activeSelectionMode = 3;
      await compare('rectangular selection');
      service._activeSelectionMode = 0;
      terminal.selectAll();
      const expected = terminal.getSelection();
      const open = () => {
        bridge.sent.length = 0;
        document.querySelector('.xterm-screen').dispatchEvent(new MouseEvent('contextmenu',
          { bubbles: true, cancelable: true }));
        return sent('contextMenuRequested').id;
      };
      const close = (id, action) => bridge.dispatchEvent(new MessageEvent('message',
        { data: { type: 'contextMenuResult', id, action } }));
      const old = open();
      const id = open();
      close(old, 'copy');
      await write('RX < FF\r\n');
      terminal.resize(66, terminal.rows);
      window.dispatchEvent(new Event('blur'));
      close(id, 'searchSelected');
      await wait(() => sent('contextMenuAction'));
      check(sent('contextMenuAction').action === 'searchSelected' &&
        sent('contextMenuAction').selectedText === expected, 'opening selection survives resize and RX');
      check(contextMenu.selection === '', 'released menu snapshot');
      terminal.selectAll();
      const cancelId = open();
      close(cancelId, null);
      close(cancelId, 'copy');
      check(!sent('contextMenuAction') && contextMenu.selection === '', 'cancelled menu is not replayed');

      // Old work may finish after a new selection, mode change, blur or clear.
      terminal.selectAll();
      copySelectedText('old');
      terminal.select(0, 0, 2);
      const latest = terminal.getSelection();
      copySelectedText('new');
      await tick(50);
      check(sent('copySelection').text === latest && bridge.sent.filter(m => m.type === 'copySelection').length === 1,
        'latest copy wins');
      window.serialMonitorSetHexSelectionHintEnabled(false);
      for (const box of [false, true]) {
        terminal.select(4, 0, terminal.cols * 3100 + 10);
        service._activeSelectionMode = box ? 3 : 0;
        const expected = terminal.getSelection();
        bridge.sent.length = 0;
        check(copySelectedText('terminal'), 'large terminal copy accepted');
        await wait(() => sent('copySelection'));
        check(sent('copySelection').text === expected, 'exact terminal copy, column mode ' + box);
      }
      service._activeSelectionMode = 0;
      terminal.selectAll();
      copySelectedText('pending');
      const supersede = open();
      close(supersede, 'copySinceLastTx');
      await tick(100);
      check(sent('contextMenuAction')?.action === 'copySinceLastTx' && !sent('copySelection'),
        'copy range cancels an earlier selection read');
      for (const [name, stop] of [['blur', () => window.dispatchEvent(new Event('blur'))],
        ['mode', () => window.serialMonitorSetHexSelectionHintEnabled(false)],
        ['resize', () => terminal.resize(70, terminal.rows)], ['clear', () => window.serialMonitorClear()]]) {
        window.serialMonitorSetHexSelectionHintEnabled(true);
        terminal.selectAll();
        updateHexSelectionHint(true);
        stop();
        await tick(50);
        check(!pendingHexCount && hexSelectionHint.style.display === 'none', 'cancel on ' + name);
      }
      await write('\x1b]777;1,1700000000000\x07RX < ' + 'AB '.repeat(65535) + 'FF\r\n');
      terminal.selectAll();
      await compare('64 KiB packet');
      return checked;
    });
    assert.deepEqual(errors, []);
    console.log('Passed', checks.length, 'HEX selection checks');
  } finally { await browser.close(); }
})().catch(error => { console.error(error); process.exitCode = 1; });

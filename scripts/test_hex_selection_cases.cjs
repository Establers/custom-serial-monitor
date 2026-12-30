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
      const inspect = () => bridge.sent.filter(m => m.type === 'inspectHexSelection');
      const reply = data => bridge.dispatchEvent(new MessageEvent('message', { data }));
      const approve = (request, matched = true) =>
        reply({ type: 'hexSelectionResult', requestId: request.requestId, matched });
      async function release(select, drag = false, afterRelease) {
        bridge.sent.length = 0;
        terminalElement.dispatchEvent(new PointerEvent('pointerdown', { button: 0, bubbles: true }));
        select();
        if (drag) {
          document.dispatchEvent(new PointerEvent('pointermove', { buttons: 1 }));
          await wait(() => !hexSelectionHintUpdateFrame);
          check(!inspect().length && hexSelectionHint.textContent === 'Len: 2\nΔt: 0ms',
            'drag shows the base hint immediately without a bridge round trip');
        }
        document.dispatchEvent(new PointerEvent('pointerup', { button: 0 }));
        afterRelease?.();
        await wait(() => !pointerSelectionGesture && !hexSelectionHintUpdateFrame && !pendingHexCount);
        check(inspect().length <= 1, 'at most one request per release');
        return inspect()[0];
      }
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
      check(!await release(() => terminal.selectAll()), 'no inspection on 4500 rows');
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
      check(!await release(() => terminal.selectAll()), 'no inspection on a 64 KiB packet');

      window.serialMonitorClear();
      window.serialMonitorSetHexSelectionHintEnabled(true);
      await write('\x1b]777;9007199254740993,1700000000000\x07RX < AA FF 00 03 04 05 06 07 08\r\n' +
        '\x1b]777;9007199254740994,1700000000010\x07TX > 41 42\r\n');
      await tick(50);
      const first = await release(() => terminal.select(5, 0, 2));
      const next = await release(() => terminal.select(7, 0, 7), true);
      check(first?.text === 'AA' && next?.text === 'FF 00' && next.start === 8 &&
        next.lineId === '9007199254740993' && first.requestId !== next.requestId,
        'short selections use distinct requests, exact line IDs and trimmed offsets');
      check(hexSelectionHint.textContent === 'Len: 2\nΔt: 0ms', 'base hint stays visible while waiting');
      check(getComputedStyle(hexSelectionHint).fontWeight === '400', 'plain HEX hint uses regular weight');
      approve(next);
      approve(first);
      check(getComputedStyle(hexSelectionHint).fontWeight === '400', 'inspected HEX values stay regular');
      check(hexSelectionHint.textContent === 'Len: 2\nΔt: 0ms\nHEX   FF 00      ASCII  ··\n' +
        'BIN   11111111 00000000\nLE    U16 255    I16 255\nBE    U16 65280  I16 -256',
        'late A cannot replace approved B');
      check(terminal.getSelection() === ' FF 00 ', 'inspection leaves original selection intact');
      copySelectedText('inspected');
      await wait(() => sent('copySelection'));
      check(sent('copySelection').text === ' FF 00 ', 'copy excludes interpretation');
      check(!await release(() => terminal.select(8, 0, 5), false, () => terminal.select(5, 1, 5)),
        'a selection moved before the release frame must not request the replacement text');

      const rejected = await release(() => terminal.select(5, 1, 5));
      approve(rejected, false);
      approve(rejected);
      check(hexSelectionHint.textContent === 'Len: 2\nΔt: 0ms', 'a negative reply is final');
      for (const [name, select] of [
        ['partial first byte', () => terminal.select(9, 0, 4)],
        ['partial last byte', () => terminal.select(8, 0, 4)],
        ['nine bytes', () => terminal.select(5, 0, 26)],
        ['prefix', () => terminal.select(0, 0, 7)],
        ['two logs', () => terminal.select(29, 0, terminal.cols - 29 + 7)],
        ['column', () => { terminal.select(8, 0, 5); service._activeSelectionMode = 3; }]
      ]) {
        check(!await release(select), 'skip ' + name);
        service._activeSelectionMode = 0;
      }
      window.serialMonitorSetHexSelectionHintEnabled(false);
      check(!await release(() => terminal.select(8, 0, 5)) && hexSelectionHint.textContent === 'Δt: 0ms',
        'Terminal mode keeps only the time difference');
      window.serialMonitorSetHexSelectionHintEnabled(true);
      for (const [name, invalidate] of [
        ['selection', () => terminal.select(5, 1, 5)],
        ['blur', () => window.dispatchEvent(new Event('blur'))],
        ['tab', () => reply({ type: 'cancelHexSelection' })],
        ['mode', () => window.serialMonitorSetHexSelectionHintEnabled(false)],
        ['resize', () => terminal.resize(9, terminal.rows)]
      ]) {
        const request = await release(() => terminal.select(8, 0, 5));
        invalidate();
        approve(request);
        check(hexSelectionHint.style.display === 'none', 'discard late approval after ' + name);
        window.serialMonitorSetHexSelectionHintEnabled(true);
      }
      await wait(() => !navigationRows.isBusy());
      const wrapped = await release(() => terminal.select(8, 0, 5));
      check(wrapped?.text === 'FF 00' && wrapped.start === 8, 'a byte split across a soft wrap');
      const later = await release(() => terminal.select(2, 1, 5));
      check(later?.text === '00 03' && later.start === 11, 'wrapped offset counts from the logical start');
      window.serialMonitorClear();
      await write('\x1b]777;9007199254740995,1700000000020\x07RX < AA FF 00 03\r\n');
      terminal.select(2, 1, 5);
      approve(later);
      check(hexSelectionHint.style.display === 'none', 'clear invalidates an identical range in a new row');
      const removed = await release(() => terminal.select(2, 1, 5));
      await write('\x1b]779;9007199254740996\x07\x1b]777;9007199254740996,1700000000030\x07RX < AA FF 00 03\r\n');
      await applyPendingRetention();
      approve(removed);
      check(hexSelectionHint.style.display === 'none', 'retention invalidates an old row before approval');

      // xterm emits scroll notifications on RX even when the user is reading
      // a stationary row of scrollback. Only a real viewport move cancels it.
      window.serialMonitorClear();
      window.serialMonitorSetAutoScrollEnabled(false);
      const row = id => '\x1b]777;' + id + ',1700000000000\x07FF 00\r\n';
      await write(Array.from({ length: terminal.rows + 10 }, (_, i) => row(i + 1)).join(''));
      terminal.scrollToTop();
      await tick(50);
      const append = async id => {
        window.serialMonitorAppendLog(row(id), false, id);
        await wait(() => bridge.sent.some(m => m.type === 'xtermAppendCompleted' && m.requestId === id && m.success));
        await tick(25);
        check(terminal.buffer.active.viewportY === 0, 'RX leaves the viewport at the top');
      };
      const stationary = await release(() => terminal.select(0, 0, 5));
      await append(1001);
      approve(stationary);
      const approved = () => hexSelectionHint.style.display === 'block' && hexSelectionHint.textContent.includes('U16 65280');
      check(approved(), 'RX at a fixed viewport preserves pending inspection');
      await append(1002);
      check(approved(), 'RX at a fixed viewport preserves approved inspection');
      terminalElement.dispatchEvent(new Event('scroll'));
      check(approved(), 'a captured scroll notification without movement is harmless');
      terminal.scrollLines(1);
      check(hexSelectionHint.style.display === 'none', 'manual scroll hides the approved hint');
      const scrolling = await release(() => terminal.select(0, 1, 5));
      terminal.scrollToTop();
      approve(scrolling);
      check(hexSelectionHint.style.display === 'none', 'manual scroll invalidates pending inspection');
      return checked;
    });
    assert.deepEqual(errors, []);
    console.log('Passed', checks.length, 'HEX selection checks');
  } finally { await browser.close(); }
})().catch(error => { console.error(error); process.exitCode = 1; });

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
          check(!inspect().length && hexSelectionHint.textContent === '2 B',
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
        check(hexSelectionHint.textContent.startsWith(bytes + ' B'), 'length ' + name);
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
      check(hexSelectionHint.textContent === '2 B', 'base hint stays visible while waiting');
      check(getComputedStyle(hexSelectionHint).fontWeight === '400', 'plain HEX hint uses regular weight');
      approve(next);
      approve(first);
      check(getComputedStyle(hexSelectionHint).fontWeight === '400', 'inspected HEX values stay regular');
      const hintText = () => hexSelectionHint.innerText.replace(/\s+/g, ' ').trim();
      const shift = down => document.dispatchEvent(new KeyboardEvent(down ? 'keydown' : 'keyup',
          { key: 'Shift', shiftKey: down, bubbles: true, cancelable: true }));
      check(hintText() === '2 B LE 255 BE 65280 (-256)', 'late A cannot replace the two compact rows for B');
      check(hexSelectionHint.offsetHeight <= 40 && hexSelectionHint.offsetWidth <= 164, 'two bytes fit two log lines');
      check(shift(true) && hintText().includes('11111111 00000000'), 'Shift shows both bytes as bits');
      check(shift(false) && hintText() === '2 B LE 255 BE 65280 (-256)' && inspect().length === 1,
        'Shift release restores the short view without a second request');
      check(terminal.getSelection() === ' FF 00 ', 'inspection leaves original selection intact');
      copySelectedText('inspected');
      await wait(() => sent('copySelection'));
      check(sent('copySelection').text === ' FF 00 ', 'copy excludes interpretation');
      check(!await release(() => terminal.select(8, 0, 5), false, () => terminal.select(5, 1, 5)),
        'a selection moved before the release frame must not request the replacement text');

      const rejected = await release(() => terminal.select(5, 1, 5));
      approve(rejected, false);
      approve(rejected);
      check(hexSelectionHint.textContent === '2 B', 'a negative reply is final');
      check(shift(true) && hintText() === '2 B', 'Shift cannot expand unverified data');
      shift(false);
      approve(await release(() => terminal.select(5, 1, 2)));
      check(hintText().includes('65') && hintText().includes('01000001') && hintText().includes('A') &&
        !hintText().includes('LE') && hexSelectionHint.offsetHeight <= 24, 'one printable byte fits a single line');
      approve(await release(() => terminal.select(5, 1, 5)));
      shift(true);
      check(hintText().includes('AB'), 'printable text is available in details');
      shift(false);
      const single = await release(() => terminal.select(8, 0, 2));
      approve(single);
      check(hintText() === '1 B 255 (-1) 11111111', 'single signed byte hides unprintable ASCII');
      const pending = await release(() => terminal.select(8, 0, 5));
      shift(true);
      approve(pending);
      check(hintText().includes('11111111 00000000'), 'Shift held while the response arrives');
      shift(false);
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
      const timed = () => hexSelectionHint.querySelector('.hex-readout .hex-label')?.textContent.trim() === 'Δt';
      check(!await release(() => terminal.select(0, 0, terminal.cols + 5)) &&
        hintText() === '4 B Δt 0ms', 'two different records with identical timestamps still show zero elapsed time');
      check(timed() && hexSelectionHint.offsetHeight <= 24 &&
        getComputedStyle(hexSelectionHint).fontWeight === '400', 'duration shares the compact HEX look');
      await release(() => terminal.select(0, 0, terminal.cols * 2 + 5));
      check(hexSelectionHint.classList.contains('inspected') && hintText() === '6 B Δt 0ms' &&
        getComputedStyle(hexSelectionHint).fontFamily.includes('JetBrains'), 'repeat release keeps the compact font');
      await append(1000);
      check(timed() && hexSelectionHint.style.display === 'block', 'stationary duration survives live RX');
      terminal.scrollLines(1);
      check(hexSelectionHint.style.display === 'none', 'scroll dismisses duration');
      terminal.scrollToTop();
      await tick(50);
      const stationary = await release(() => terminal.select(0, 0, 5));
      await append(1001);
      approve(stationary);
      const screen = terminalElement.querySelector('.xterm-screen').getBoundingClientRect();
      check(hexSelectionHint.getBoundingClientRect().left >= screen.left + 5 * screen.width / terminal.cols,
        'nearby whitespace keeps short RX records visible');
      const approved = () => hexSelectionHint.style.display === 'block' && hintText() === '2 B LE 255 BE 65280 (-256)';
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
      shift(true);
      check(hexSelectionHint.style.display === 'none', 'Shift cannot revive an expired selection');
      shift(false);
      window.serialMonitorClear();
      terminal.resize(90, terminal.rows);
      await wait(() => !navigationRows.isBusy());
      await write('\x1b]777;401,1700000000000\x0700 00 80 3F FF FF FF FF FF FF FF FF\r\n' +
        '\x1b]777;402,1700000000123\x0741 42\r\n');
      approve(await release(() => terminal.select(0, 0, 5)));
      check(hintText() === '2 B LE/BE 0' && hexSelectionHint.offsetHeight <= 24, 'identical byte orders combine');
      approve(await release(() => terminal.select(0, 0, 11)));
      check(hintText() === '4 B LE 1065353216 BE 32831', 'compact integer view excludes long floats');
      shift(true);
      check(hintText().includes('F32 1') && hintText().includes('4.600602988224807e-41'), 'both float orders keep precision');
      shift(false);
      approve(await release(() => terminal.select(12, 0, 23)));
      check(hintText() === '8 B LE/BE 18446744073709551615 (-1)', '64 bit integers keep all digits');
      shift(true);
      check(hintText().includes('F64 NaN'), '64 bit detail includes the IEEE special value');
      shift(false);
      check(!await release(() => terminal.select(0, 0, terminal.cols + 5)) &&
        hintText() === '14 B Δt 123ms' && timed(), 'length and elapsed time share one compact row');
      shift(true);
      shift(false);
      check(hintText() === '14 B Δt 123ms' && !inspect().length, 'Shift never requests a multi-record value');
      await release(() => terminal.select(0, 0, terminal.cols));
      check(hintText() === '12 B', 'end at column zero does not count the following log');
      await release(() => terminal.select(0, 0, terminal.cols + 5));
      check(timed() && hintText() === '14 B Δt 123ms', 'timing returns after a plain byte count');
      window.serialMonitorClear();
      terminal.resize(10, terminal.rows);
      await wait(() => !navigationRows.isBusy());
      await write('\x1b]777;411,1700000000000\x0700 01 02 03 04 05\r\n' +
        '\x1b]777;412,1700000000030\x0706 07\r\n\x1b]777;413,1700000000080\x0708 09\r\n');
      const within = await release(() => terminal.select(0, 0, 17));
      check(within?.text === '00 01 02 03 04 05' && hintText() === '6 B',
        'a soft wrap is still a single log');
      document.dispatchEvent(new PointerEvent('pointercancel'));
      terminalElement.dispatchEvent(new PointerEvent('pointerdown', { button: 0, bubbles: true }));
      terminal.select(0, 0, 25);
      document.dispatchEvent(new PointerEvent('pointermove', { buttons: 1 }));
      await wait(() => !hexSelectionHintUpdateFrame);
      check(timed() && hintText() === '8 B Δt 30ms', 'drag shows elapsed time across a soft wrap and a record break');
      const liveHint = hexSelectionHint.firstElementChild;
      terminal.select(0, 0, 35);
      document.dispatchEvent(new PointerEvent('pointermove', { buttons: 1 }));
      await wait(() => !hexSelectionHintUpdateFrame);
      check(hintText() === '10 B Δt 80ms' && liveHint === hexSelectionHint.firstElementChild,
        'changing the endpoint updates existing timing cells');
      document.dispatchEvent(new PointerEvent('pointerup', { button: 0 }));
      await wait(() => !pointerSelectionGesture && !hexSelectionHintUpdateFrame);
      approve(within);
      check(timed() && hintText() === '10 B Δt 80ms', 'late single-record approval cannot replace elapsed time');
      terminal.resize(90, terminal.rows);
      check(hexSelectionHint.style.display === 'none', 'reflow invalidates elapsed time');
      await wait(() => !navigationRows.isBusy());
      window.serialMonitorClear();
      await write('\x1b]777;421\x0700 01\r\n\x1b]777;422,1700000000030\x0702 03\r\n');
      await release(() => terminal.select(0, 0, terminal.cols + 5));
      check(!timed() && hintText() === '4 B', 'missing time is never displayed as zero');
      const view = SerialMonitorHexInspection.readout('FF 00');
      SerialMonitorHexInspection.render(hexSelectionHint, view, 148, 40, false);
      check(hexSelectionHint.offsetWidth <= 148 && hexSelectionHint.offsetHeight <= 40 &&
        hintText() === '2 B LE 255 BE 65280 (-256)', 'compact inset in a narrow pane');
      SerialMonitorHexInspection.render(hexSelectionHint, view, 96, 120, false);
      check(hexSelectionHint.offsetWidth <= 96 && hintText().includes('65280 (-256)'), 'wrap without splitting digits');
      SerialMonitorHexInspection.render(hexSelectionHint, view, 60, 38, true);
      check(hintText() === '2 B', 'a tiny pane falls back to byte count without clipping');
      return checked;
    });
    assert.deepEqual(errors, []);
    console.log('Passed', checks.length, 'HEX selection checks');
  } finally { await browser.close(); }
})().catch(error => { console.error(error); process.exitCode = 1; });

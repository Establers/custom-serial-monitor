const assert = require('node:assert/strict');
const path = require('node:path');
const fs = require('node:fs');
const { chromium } = require('playwright');

(async () => {
  const browser = await chromium.launch({ headless: true, executablePath: process.env.CHROMIUM_PATH });
  try {
    const page = await browser.newPage({ viewport: { width: 900, height: 460 } });
    page.setDefaultTimeout(5000);
    const errors = [];
    page.on('pageerror', e => errors.push(e.message));
    await page.addInitScript(() => {
      window.messages = [];
      window.chrome.webview = {
        postMessage: m => messages.push(m),
        addEventListener: (_, callback) => { window.deliver = data => callback({ data }); }
      };
    });
    const url = file => 'http://127.0.0.1/' + file;
    const assets = path.resolve(__dirname, '../SerialMonitor.WinUI/Assets/xterm');
    await page.route(url('**'), route => {
      const file = path.resolve(assets, '.' + new URL(route.request().url()).pathname);
      return file.startsWith(assets + path.sep) && fs.existsSync(file) ?
        route.fulfill({ path: file }) : route.abort();
    });
    const send = data => page.evaluate(message => deliver(message), data);
    const snapshot = () => page.evaluate(() => terminal.buffer.active.getLine(0).translateToString(true));
    if (process.env.SM_CAPTURE) {
      await page.goto(url('index.html') + '?colorScheme=dark');
      await page.evaluate(() => {
        window.serialMonitorSetDirectInput(true, 1, false);
        window.serialMonitorAppendDirectOutput('U-Boot 2026.01\r\nStarting kernel ...\r\n' +
          '[    0.000000] Linux version 6.12.0\r\n[    0.384152] console [ttyS0] enabled\r\n' +
          '[    1.267049] eth0: Link is Up\r\n[  OK  ] Started Device Application.\r\n\r\nboard login: ', 1, true, 1);
      });
      await page.waitForFunction(() => messages.some(m => m.requestId === 1));
      await page.screenshot({ path: path.join(process.env.SM_CAPTURE, 'serial-before.png') });
    }
    await page.goto(url('ssh.html'));
    const standard = { type: 'settings', light: false, fontFamily: 'Consolas, "Cascadia Mono", monospace',
      fontSize: 13, maxPasteLength: 1024 * 1024 };
    const custom = { ...standard, light: true, fontFamily: '"JetBrains Mono Bundled", Consolas, monospace', fontSize: 14 };
    const checkFont = async expected => {
      await page.waitForFunction(({ fontFamily, fontSize }) =>
        terminal.options.fontFamily === fontFamily && terminal.options.fontSize === fontSize, expected);
    };
    await page.waitForFunction(() => messages.some(m => m.type === 'requestSettings'));
    assert.equal(await page.evaluate(() => messages.some(m => m.type === 'resize' || m.type === 'ready')), false);
    await send(standard);
    await page.waitForFunction(() => messages.some(m => m.type === 'ready'));
    await checkFont(standard);
    // A failed login leaves only the empty sizing terminal. Correcting the
    // address must discard its query without replacing the focused input.
    await send({ type: 'find' });
    await page.locator('#query').fill('previous endpoint');
    await page.evaluate(() => { window.sizingInput = terminal.textarea; });
    await send({ type: 'clear', keepEmpty: true });
    assert.deepEqual(await page.evaluate(() => [
      terminal.textarea === window.sizingInput, terminal.options.disableStdin,
      document.getElementById('find').hidden, document.getElementById('query').value
    ]), [true, true, true, ''], 'An unused terminal stays attached and private until the first login');
    const initialGrid = await page.evaluate(() => ({ cols: terminal.cols, rows: terminal.rows }));
    await send({ type: 'start', session: 1 });
    await checkFont(standard);
    assert.deepEqual(await page.evaluate(() => ({ cols: terminal.cols, rows: terminal.rows })), initialGrid);
    await page.keyboard.type('ls');
    await page.keyboard.press('ArrowUp');
    await page.keyboard.press('Control+c');
    for (const key of ['Control+Tab', 'Control+Shift+Tab', 'Control+t', 'Control+Shift+t', 'Control+Shift+p'])
      await page.keyboard.press(key);
    assert.deepEqual(await page.evaluate(() => messages.filter(m => m.type === 'shortcut').map(m => m.action)),
      ['NextTab', 'PreviousTab', 'NewSerialTab', 'ReopenSerialTab', 'SshQuickCommands']);
    assert.equal(await snapshot(), '');
    assert.equal(await page.evaluate(() => messages.filter(m => m.type === 'input').map(m => m.data).join('')), 'ls\x1b[A\x03');
    await page.keyboard.press('Control+Shift+q');
    await page.keyboard.press('F1');
    assert.equal(await page.evaluate(() => messages.filter(m => m.type === 'shortcut').length), 5);
    const output = (bytes, sequence, session = 1) =>
      send({ type: 'output', session, bytes: Buffer.from(bytes).toString('base64'), sequence });
    const text = Buffer.from('보드\x1b[32m OK\x1b[0m');
    await output(text.subarray(0, 1), 1);
    await output(text.subarray(1), 2);
    await page.waitForFunction(() => messages.some(m => m.sequence === 2));
    assert.equal(await snapshot(), '보드 OK');
    // A reply and a keystroke can contain identical bytes. Classify by origin.
    await page.evaluate(() => { messages.length = 0; terminal.input('\x1b[0n'); });
    await output('\x1b[5n\x1b[6n', 10);
    await page.waitForFunction(() => messages.some(m => m.sequence === 10));
    const replies = await page.evaluate(() => messages.filter(m => ['input', 'reply'].includes(m.type)));
    assert.deepEqual(replies.map(m => m.type), ['input', 'reply', 'reply']);
    assert.deepEqual(replies.map(m => m.session), [1, 1, 1]);
    assert.equal(replies[0].data, '\x1b[0n');
    assert.equal(replies[1].data, '\x1b[0n');
    assert.match(replies[2].data, /^\x1b\[\d+;\d+R$/);
    const clipboardMessages = () => page.evaluate(() =>
      messages.splice(0).filter(m => ['copy', 'paste', 'input', 'pasteTooLarge'].includes(m.type)));
    const paste = text => page.evaluate(value => {
      const clipboardData = new DataTransfer();
      clipboardData.setData('text/plain', value);
      terminal.textarea.dispatchEvent(new ClipboardEvent('paste', { clipboardData, bubbles: true, cancelable: true }));
    }, text);
    await clipboardMessages();
    await page.evaluate(() => terminal.select(0, 0, 7));
    for (const key of ['Control+c', 'Control+Shift+c', 'Control+Insert']) {
      await page.keyboard.press(key);
      assert.deepEqual(await clipboardMessages(), [{ type: 'copy', session: 1, data: '보드 OK' }], key);
    }
    await page.evaluate(() => terminal.clearSelection());
    await page.keyboard.press('Control+c');
    assert.deepEqual(await clipboardMessages(), [{ type: 'input', session: 1, data: '\x03' }]);
    // Synthetic keys exercise xterm without reading the desktop clipboard.
    for (const [key, keyCode, ctrlKey, shiftKey] of [
      ['v', 86, true, false], ['V', 86, true, true], ['Insert', 45, false, true]
    ]) {
      const allowed = await page.evaluate(options => terminal.textarea.dispatchEvent(new KeyboardEvent('keydown',
        { ...options, bubbles: true, cancelable: true })), { key, keyCode, ctrlKey, shiftKey });
      assert.ok(allowed, 'WebView must receive the paste shortcut');
      assert.deepEqual(await clipboardMessages(), [], 'No control byte before the paste event');
    }
    await paste('한글 😀\r\nnext\n');
    assert.deepEqual(await clipboardMessages(), [{ type: 'paste', session: 1, data: '한글 😀\rnext\r' }]);
    await output('\x1b[?2004h', 12);
    await page.waitForFunction(() => messages.some(m => m.sequence === 12));
    const long = 'a'.repeat(65535) + '😀';
    await paste(long);
    assert.deepEqual(await clipboardMessages(), [{ type: 'paste', session: 1, data: '\x1b[200~' + long + '\x1b[201~' }]);
    await paste('x'.repeat(1024 * 1024 + 1));
    assert.deepEqual(await clipboardMessages(), [{ type: 'pasteTooLarge', session: 1 }]);
    const previous = await page.evaluate(() => ({ cols: terminal.cols, rows: terminal.rows }));
    await page.setViewportSize({ width: 710, height: 410 });
    await page.waitForFunction(size => messages.some(m => m.type === 'resize' && m.session === 1 &&
      m.cols < size.cols && m.rows < size.rows && m.cols === terminal.cols && m.rows === terminal.rows), previous);
    await send(custom);
    await checkFont(custom);
    assert.equal(await page.evaluate(() => document.fonts.check('14px "JetBrains Mono Bundled"')), true);
    assert.equal(await page.evaluate(() => terminal.options.theme.background), '#ffffff');
    assert.equal(await snapshot(), '보드 OK');
    await send({ type: 'stop', session: 1 });
    await page.keyboard.type('ignore');
    await paste('stale');
    assert.deepEqual(await clipboardMessages(), []);
    await page.evaluate(() => terminal.select(0, 0, 7));
    await page.keyboard.press('Control+Shift+c');
    assert.deepEqual(await clipboardMessages(), [{ type: 'copy', session: 0, data: '보드 OK' }]);
    assert.equal(await snapshot(), '보드 OK');
    await send({ type: 'clear' });
    assert.equal(await snapshot(), '');
    await send({ type: 'start', session: 2 });
    await output('stale', 3);
    await output('new', 4, 2);
    await page.waitForFunction(() => messages.some(m => m.sequence === 4));
    assert.equal(await snapshot(), 'new');
    assert.deepEqual(await clipboardMessages(), []);
    assert.equal(await page.evaluate(() => typeof window.serialMonitorAppendLog), 'undefined');
    await checkFont(custom);
    await send(standard);
    await checkFont(standard);
    await send({ type: 'start', session: 3 });
    await checkFont(standard);
    if (process.env.SM_CAPTURE) {
      await page.setViewportSize({ width: 900, height: 460 });
      await output('root@board:~# systemctl status myapp\r\n\x1b[32m●\x1b[0m myapp.service - Device Application\r\n' +
        '     Loaded: loaded (/etc/systemd/system/myapp.service; enabled)\r\n' +
        '     Active: \x1b[32mactive (running)\x1b[0m\r\n\r\nroot@board:~# ls\r\n' +
        '\x1b[94mconfig    logs\x1b[0m    app    config.json\r\nroot@board:~# ', 5, 3);
      await page.waitForFunction(() => messages.some(m => m.sequence === 5));
      await page.evaluate(() => document.fonts.ready);
      await page.screenshot({ path: path.join(process.env.SM_CAPTURE, 'ssh-after.png') });
    }
    await send({ ...standard, keywords: ['ERROR, [fail]', 'WARN', 'PASS', 'DEBUG'] });
    await send({ type: 'start', session: 4 });
    await output('보드 ERROR\r\nerror [fail] PASSIVE\r\n', 40, 4);
    await page.waitForFunction(() => messages.some(m => m.sequence === 40));
    await page.waitForFunction(() => terminal.markers.length === 3);
    await clipboardMessages();
    await page.keyboard.press('Control+Shift+f');
    await page.locator('#query').fill('ERROR');
    await page.waitForFunction(() => document.querySelector('#count').textContent.endsWith('/2'));
    await page.keyboard.press('Enter');
    await page.keyboard.press('Shift+Enter');
    await page.click('#matchCase');
    await page.waitForFunction(() => document.querySelector('#count').textContent === '1/1');
    await page.keyboard.press('Escape');
    assert.equal(await page.locator('#find').isVisible(), false);
    assert.deepEqual(await clipboardMessages(), []);
    await send({ type: 'stop', session: 4 });
    await send({ type: 'find' });
    await page.locator('#query').fill('보드');
    await page.waitForFunction(() => terminal.getSelection() === '보드');
    await send({ type: 'start', session: 5 });
    if (process.env.SM_CAPTURE) {
      await output('root@board:~# ', 49, 5);
      await page.waitForFunction(() => messages.some(m => m.sequence === 49));
      await page.screenshot({ path: path.join(process.env.SM_CAPTURE, 'ssh-reconnect.png') });
    }
    await page.keyboard.type(' data');
    await page.keyboard.press('Enter');
    assert.deepEqual(await clipboardMessages(), [], 'Reconnect must not forward search input to the new shell');
    assert.equal(await page.locator('#query').inputValue(), '보드 data');
    await send({ type: 'focus' });
    await page.keyboard.type('tab');
    await page.keyboard.press('Enter');
    assert.deepEqual(await clipboardMessages(), [], 'Returning to the tab must keep search focus');
    assert.equal(await page.locator('#query').inputValue(), '보드 datatab');
    await page.keyboard.press('Escape');
    await send({ type: 'focus' });
    await page.keyboard.type('q');
    assert.deepEqual(await clipboardMessages(), [{ type: 'input', session: 5, data: 'q' }]);
    await send(standard);
    await output('ERROR', 50, 5);
    await page.waitForFunction(() => messages.some(m => m.sequence === 50));
    assert.equal(await page.evaluate(() => terminal.markers.length), 0);
    await send({ type: 'find' });
    await send({ type: 'stop', session: 5 });
    await send({ type: 'clear' });
    assert.equal(await page.locator('#query').inputValue(), '', 'Changing the login clears the previous query');
    assert.equal(await page.locator('#find').isVisible(), false);
    await page.setViewportSize({ width: 682, height: 260 });
    await send({ type: 'start', session: 6 });
    const width = await page.evaluate(() => terminal.cols);
    await output(Array.from({ length: 610 }, (_, i) =>
      i === 0 ? 'uart0   RX   frame=0001'.padEnd(width - 9) + 'TIMEOUT\r\n' :
      'uart' + (i % 4) + '   TIMEOUT   RX   frame=' + String(i + 1).padStart(4, '0') + '\r\n').join(''), 60, 6);
    await page.waitForFunction(() => messages.some(m => m.sequence === 60));
    await page.keyboard.press('Control+Shift+f');
    await page.locator('#query').fill('TIMEOUT');
    const result = () => page.locator('#count').textContent();
    const first = await result();
    const searchBox = () => page.locator('#find').boundingBox();
    assert.ok((await searchBox()).y > 130, 'Top-right hit should be visible above the search box');
    if (process.env.SM_CAPTURE)
      await page.screenshot({ path: path.join(process.env.SM_CAPTURE, 'ssh-count.png') });
    await page.keyboard.press('Shift+Enter');
    const last = await result();
    assert.ok((await searchBox()).y < 130, 'Search box returns to the top for an unobstructed hit');
    if (process.env.SM_CAPTURE)
      await page.screenshot({ path: path.join(process.env.SM_CAPTURE, 'ssh-last.png') });
    assert.deepEqual([first, last], ['1/610', '610/610']);
    assert.ok(await page.evaluate(() => terminal.markers.length <= 501), 'Count without decorating every result');
    await page.keyboard.press('Enter');
    assert.equal(await result(), '1/610');
    await output('TIMEOUT  보드 TIMEOUT  timeout\r\n', 61, 6);
    await page.waitForFunction(() => document.querySelector('#count').textContent.endsWith('/612'));
    await page.click('#matchCase');
    assert.equal(await result(), '1/613');
    await page.keyboard.press('Shift+Enter');
    assert.equal(await result(), '613/613');
    await page.keyboard.press('Shift+Enter');
    assert.equal(await result(), '612/613');
    await page.keyboard.press('Shift+Enter');
    assert.equal(await result(), '611/613');
    await page.keyboard.press('Escape');

    await send({ type: 'start', session: 7 });
    const columns = await page.evaluate(() => terminal.cols);
    await output('PING\r\n'.repeat(500) + '.'.repeat(columns - 2) + 'ping\r\n', 70, 7);
    await page.waitForFunction(() => messages.some(m => m.sequence === 70));
    await send({ type: 'find' });
    await page.locator('#query').fill('PING');
    assert.equal(await result(), '1/501', 'Include a match spanning wrapped rows');
    await page.click('#matchCase');
    assert.equal(await result(), '1/500', 'Exactly 500 case-sensitive results');
    await page.locator('#query').fill('absent');
    assert.equal(await result(), '0/0');
    await page.keyboard.press('Escape');

    await page.setViewportSize({ width: 682, height: 150 });
    await send({ type: 'start', session: 8 });
    await output('root@board:~# journalctl -u sensor -n 5\r\n' +
      '14:26:00 INFO  sensor service started\r\n14:26:01 WARN  i2c retry\r\n' +
      '14:26:03 ERROR sensor timeout\r\n14:26:04 DEBUG bus reset\r\n14:26:05 OK    sensor ready\r\nroot@board:~# ', 80, 8);
    await page.waitForFunction(() => messages.some(m => m.sequence === 80));
    await send({ type: 'find' });
    if (await page.locator('#matchCase').getAttribute('aria-pressed') === 'true') await page.click('#matchCase');
    await page.mouse.move(0, 0);
    await page.locator('#query').fill('');
    assert.equal((await searchBox()).height, 30, 'Empty search bar height');
    await page.locator('#query').fill('sensor');
    async function checkFindBar(theme) {
      await page.waitForFunction(() => document.querySelectorAll('.xterm-find-result-decoration').length >= 4);
      if (process.env.SM_CAPTURE)
        await page.screenshot({ path: path.join(process.env.SM_CAPTURE, 'ssh-find-' + theme + '.png') });
      assert.equal(await result(), '1/4');
      const box = await searchBox();
      assert.deepEqual([box.width, box.height], [300, 30], 'Keep the compact search bar size');
      assert.ok(await page.evaluate(() => ['matchCase', 'count'].every(id =>
        getComputedStyle(document.getElementById(id)).fontSize === '12px')), 'Search controls use 12px text');
      const input = await page.locator('#query').evaluate(query => {
        const field = query.parentElement;
        const style = getComputedStyle(field);
        return [field.offsetHeight, getComputedStyle(query).fontSize, style.borderRadius,
          style.borderTopWidth, style.borderBottomWidth, style.borderBottomColor !== style.borderTopColor];
      });
      assert.deepEqual(input, [24, '12px', '4px', '1px', '2px', true], 'Match the focused WinUI compact input');
      assert.ok(await page.evaluate(() => [...document.querySelectorAll('.xterm-find-result-decoration')].every(hit => {
        const style = getComputedStyle(hit);
        return style.outlineStyle === 'none' && style.borderStyle === 'none';
      })), 'Active and other search results use a fill without an outline');
    }
    await checkFindBar('dark');
    await send({ ...standard, light: true, findAccent: '#1267a9' });
    await page.waitForFunction(() => document.querySelector('#find').classList.contains('light'));
    await checkFindBar('light');
    assert.equal(await page.locator('#query').evaluate(input => getComputedStyle(input.parentElement).borderBottomColor),
      'rgb(18, 103, 169)', 'Use the host accent on the input underline');
    await page.locator('#query').blur();
    assert.deepEqual(await page.locator('#query').evaluate(input =>
      [input.parentElement.offsetHeight, getComputedStyle(input.parentElement).borderBottomWidth]),
      [24, '1px'], 'Leaving the input keeps its height');
    assert.equal((await searchBox()).height, 30);
    await page.locator('#query').focus();
    const wideCols = await page.evaluate(() => terminal.cols);
    await page.setViewportSize({ width: 260, height: 150 });
    await page.waitForFunction(cols => terminal.cols < cols, wideCols);
    assert.ok(await page.evaluate(() => {
      const bar = document.querySelector('#find');
      return bar.scrollWidth <= bar.clientWidth && bar.getBoundingClientRect().left >= 0 &&
        document.querySelector('#query').clientWidth >= 70;
    }), 'The query and navigation controls fit a narrow terminal');
    await page.click('#next');
    assert.equal(await result(), '2/4');
    await page.click('#previous');
    assert.equal(await result(), '1/4');
    await page.click('#close');
    assert.equal(await page.locator('#find').isVisible(), false);
    await send({ type: 'start', session: 9 });
    await page.evaluate(() => new Promise(resolve => terminal.write('old\r\nprompt> ', resolve)));
    await page.evaluate(() => { messages.length = 0; });
    const wheel = (deltaY,ctrlKey) => page.evaluate(({deltaY,ctrlKey}) =>
      document.querySelector('#terminal').dispatchEvent(new WheelEvent('wheel',
        {deltaY, ctrlKey, bubbles:true, cancelable:true})), {deltaY,ctrlKey});
    await wheel(-100, false);
    await checkFont(standard);
    assert.equal(await wheel(-100, true),false);
    await page.waitForFunction(() => terminal.options.fontSize === 14);
    await wheel(100, true);
    await checkFont(standard);
    await send({type:'clearScreen',session:8});
    assert.equal(await snapshot(),'old');
    await send({type:'clearScreen',session:9});
    assert.equal(await snapshot(),'prompt> ');
    assert.ok(await page.evaluate(() => messages.every(m => m.type === 'resize')));

    // A horizontal splitter can stop exactly on a multiple of the text row height.
    await send({ type: 'start', session: 10 });
    await output('ready\r\n'.repeat(24) + 'root@board:~# ping gateway', 100, 10);
    const prompt = page.locator('.xterm-rows > :last-child').filter({ hasText: 'ping gateway' });
    const rowHeight = (await prompt.boundingBox()).height;
    for (const lines of [16, 10]) {
      const height = Math.ceil(lines * rowHeight);
      const oldRows = await page.evaluate(() => terminal.rows);
      await page.setViewportSize({ width: 682, height });
      await page.waitForFunction(rows => terminal.rows !== rows, oldRows);
      const box = await prompt.boundingBox();
      assert.ok(box.y + box.height <= height, `SSH prompt ends at ${box.y + box.height}px in a ${height}px pane`);
    }
    // Chromium still marks a real Ctrl+Tab as composing while a Korean
    // syllable is underlined. xterm must not turn it into shell completion.
    const cdp = await page.context().newCDPSession(page);
    for (const [modifiers, action] of [[2, 'NextTab'], [10, 'PreviousTab']]) {
      await send({ type: 'start', session: 11 });
      await page.evaluate(() => { messages.length = 0; });
      await cdp.send('Input.imeSetComposition', { text: 'ㅇ', selectionStart: 1, selectionEnd: 1 });
      await page.locator('.composition-view.active').waitFor();
      const tab = { key: 'Tab', code: 'Tab', windowsVirtualKeyCode: 9, modifiers };
      await cdp.send('Input.dispatchKeyEvent', { ...tab, type: 'rawKeyDown' });
      await cdp.send('Input.dispatchKeyEvent', { ...tab, type: 'rawKeyDown', autoRepeat: true });
      await cdp.send('Input.dispatchKeyEvent', { ...tab, type: 'keyUp' });
      assert.deepEqual(await page.evaluate(() => messages.filter(m => m.type !== 'resize')),
        [{ type: 'shortcut', session: 11, action }], 'Only one tab change, no preedit or Tab on the wire');
      await cdp.send('Input.insertText', { text: '아' });
      await page.waitForFunction(() => messages.some(m => m.type === 'input'));
      await page.keyboard.press('Tab');
      assert.deepEqual(await clipboardMessages(), [
        { type: 'input', session: 11, data: '아' },
        { type: 'input', session: 11, data: '\t' }
      ], 'The IME can still commit once, and plain Tab still belongs to the shell');
    }
    await cdp.detach();
    await send({ ...standard, conptyBuild: 26100 });
    await send({ type: 'start', session: 12 });
    const menu = sgr => page.evaluate(async style => {
      await new Promise(resolve => terminal.write('\x1b[H\x1b[0;' + style + 'mChoose\x1b[0m', resolve));
      return terminalScreen(12);
    }, sgr);
    const normal = await menu('0');
    const dim = await menu('2');
    assert.deepEqual(dim.lines, normal.lines);
    assert.equal(dim.styles[0].dim, true);
    assert.equal(dim.styles[0].end, 6);
    const styled = await menu('3;9');
    assert.ok(styled.styles[0].italic && styled.styles[0].strike);
    const palette = (await menu('38;5;1;48;5;2')).styles[0];
    const rgb = (await menu('38;2;0;0;1;48;2;0;0;2')).styles[0];
    assert.equal(palette.fg, rgb.fg);
    assert.notEqual(palette.fgMode, rgb.fgMode);
    assert.notEqual(palette.bgMode, rgb.bgMode);
    // Keep the text inset while fitting every whole cell inside the available space.
    for (const [width, height] of [[720, 190], [305, 147], [997, 463]]) {
      await page.setViewportSize({ width, height });
      await page.waitForFunction(() => {
        const size = fit.proposeDimensions();
        return terminal.rows === size.rows && terminal.cols === size.cols;
      });
      const box = await page.locator('#terminal').boundingBox();
      assert.deepEqual(box, { x: 10, y: 8, width: width - 14, height: height - 12 });
      const grid = await page.locator('.xterm-screen').boundingBox();
      const { rows, cols } = await page.evaluate(() => ({ rows: terminal.rows, cols: terminal.cols }));
      assert.ok(grid.y === box.y && grid.height <= box.height && box.height - grid.height < grid.height / rows);
      assert.ok(grid.x === box.x && grid.width <= box.width && box.width - grid.width < 14 + grid.width / cols);
    }
    assert.deepEqual(errors, []);
    console.log('PASS SSH input, clipboard shortcuts, paste framing and limits, tabs, UTF-8, resize, theme, reconnect and search counts');
  } finally { await browser.close(); }
})().catch(error => { console.error(error); process.exitCode = 1; });

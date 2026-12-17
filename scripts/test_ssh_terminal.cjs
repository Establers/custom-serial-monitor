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
    const standard = { type: 'settings', light: false, fontFamily: 'Consolas, "Cascadia Mono", monospace', fontSize: 13 };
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
    const initialGrid = await page.evaluate(() => ({ cols: terminal.cols, rows: terminal.rows }));
    await send({ type: 'start', session: 1 });
    await checkFont(standard);
    assert.deepEqual(await page.evaluate(() => ({ cols: terminal.cols, rows: terminal.rows })), initialGrid);
    await page.keyboard.type('ls');
    await page.keyboard.press('ArrowUp');
    await page.keyboard.press('Control+c');
    for (const key of ['Control+Tab', 'Control+Shift+Tab', 'Control+t', 'Control+Shift+t'])
      await page.keyboard.press(key);
    assert.deepEqual(await page.evaluate(() => messages.filter(m => m.type === 'shortcut').map(m => m.action)),
      ['NextTab', 'PreviousTab', 'NewSerialTab', 'ReopenSerialTab']);
    assert.equal(await snapshot(), '');
    assert.equal(await page.evaluate(() => messages.filter(m => m.type === 'input').map(m => m.data).join('')), 'ls\x1b[A\x03');
    const output = (bytes, sequence, session = 1) =>
      send({ type: 'output', session, bytes: Buffer.from(bytes).toString('base64'), sequence });
    const text = Buffer.from('보드\x1b[32m OK\x1b[0m');
    await output(text.subarray(0, 1), 1);
    await output(text.subarray(1), 2);
    await page.waitForFunction(() => messages.some(m => m.sequence === 2));
    assert.equal(await snapshot(), '보드 OK');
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
    assert.equal(await snapshot(), '보드 OK');
    await send({ type: 'clear' });
    assert.equal(await snapshot(), '');
    await send({ type: 'start', session: 2 });
    await output('stale', 3);
    await output('new', 4, 2);
    await page.waitForFunction(() => messages.some(m => m.sequence === 4));
    assert.equal(await snapshot(), 'new');
    assert.equal(await page.evaluate(() => messages.filter(m => m.type === 'input').length), 4);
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
    assert.deepEqual(errors, []);
    console.log('PASS SSH terminal input, tab shortcuts, split UTF-8, PTY resize, theme, isolation and reconnect');
  } finally { await browser.close(); }
})().catch(error => { console.error(error); process.exitCode = 1; });

const assert = require('node:assert/strict');
const path = require('node:path');
const { chromium } = require('playwright');

(async () => {
  const browser = await chromium.launch({ headless: true, executablePath: process.env.CHROMIUM_PATH });
  try {
    const page = await browser.newPage({ viewport: { width: 780, height: 380 } });
    page.setDefaultTimeout(4000);
    const errors = [];
    page.on('pageerror', e => errors.push(e.message));
    await page.addInitScript(() => {
      window.messages = [];
      window.chrome.webview = {
        postMessage: data => messages.push(data),
        addEventListener: (_, handler) => { window.receive = data => handler({ data }); }
      };
    });
    const root = path.resolve(__dirname, '../SerialMonitor.WinUI/Assets/xterm');
    await page.route('**/*', route => {
      const file = path.resolve(root, '.' + new URL(route.request().url()).pathname);
      return file.startsWith(root + path.sep) ? route.fulfill({ path: file }) : route.abort();
    });
    await page.goto('http://127.0.0.1/sftp-editor.html');
    const send = msg => page.evaluate(m => receive(m), msg);
    const load = (kind, text) => send({type:'load', kind, text, labels:{line:'Ln',column:'Col',find:'Search'},
      format:'UTF-8 · LF', name:'sample.'+kind, limit:512, lang:'en', focus:true});
    const snapshot = () => page.evaluate(() => remoteEditor.snapshot());
    const dirty = () => page.evaluate(() => remoteEditor.dirty());
    const press = key => page.keyboard.press(key);
    for (const [kind,text] of Object.entries({json:'{"name":"한글"}',ini:'[board]\nname=sample',
      sh:'#!/bin/sh\necho hello',log:'INFO ready\nERROR test'})) {
      await load(kind,text);
      assert.equal(await snapshot(),text);
      assert.equal(await dirty(),false);
      await page.locator('.cm-line span').first().waitFor();
    }
    const original = '<img onerror=alert(1)> hello\nworld';
    await load('txt',original);
    const gutterColor = () => page.locator('.cm-gutters').evaluate(x => getComputedStyle(x).backgroundColor);
    assert.equal(await gutterColor(),'rgb(24, 26, 30)');
    assert.equal(await page.locator('img').count(),0);
    await press('Control+End');
    await page.keyboard.insertText(' 한글!');
    assert.equal(await dirty(),true);
    await press('Control+z');
    assert.equal(await dirty(),false);
    await press('Control+y');
    await press('Control+s');
    assert.equal(await page.evaluate(() => messages.at(-1).type),'save');
    assert.equal(await snapshot(),original + ' 한글!');
    await press('x');
    assert.equal(await snapshot(),original + ' 한글!');
    await send({type:'finish',saved:false});
    assert.equal(await dirty(),true);
    await press('Control+f');
    const field = page.locator('.find input');
    await field.fill('world');
    await press('Enter');
    await page.locator('.cm-searchMatch').first().waitFor();
    await press('Escape');
    assert.equal(await field.count(),0);
    await send({type:'finish',saved:true});
    assert.equal(await dirty(),false);
    await page.keyboard.insertText('x');
    assert.equal(await dirty(),true);
    await press('Control+z');
    assert.equal(await dirty(),false);
    await press('Control+z');
    assert.equal(await dirty(),true);
    assert.equal(await snapshot(),original);
    await send({type:'finish',saved:false});
    await press('Control+y');
    assert.equal(await dirty(),false);
    await page.keyboard.insertText('x'.repeat(600));
    assert.equal(await dirty(),false);
    assert.ok(await page.evaluate(() => messages.some(m => m.type === 'limit')));
    await page.setViewportSize({width:290,height:210});
    await send({type:'theme',light:true});
    assert.equal(await gutterColor(),'rgb(255, 255, 255)');
    await send({type:'find'});
    assert.ok(await page.evaluate(() => document.body.scrollWidth <= innerWidth));
    assert.deepEqual(errors,[]);
    console.log('PASS editor modes, inert text, undo, save, lock, search, size limit and narrow layout');
  } finally { await browser.close(); }
})().catch(e => { console.error(e); process.exitCode = 1; });

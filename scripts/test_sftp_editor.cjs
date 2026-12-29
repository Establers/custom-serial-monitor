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
    const load = (kind, text, options = {}) => send({type:'load', kind, text, labels:{line:'Ln',column:'Col',find:'Search'},
      format:'UTF-8 · LF', name:'sample.'+kind, limit:512, lang:'en', focus:true, ...options});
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
    // Use small byte budgets to exercise both sides of the exact on-disk limit.
    for (const [body, last, options] of [
      ['한', '글', {limit:6}], ['abc', '😀', {limit:7}],
      ['한', 'a', {limit:7,bom:true}], ['a\n', 'b', {limit:4,crlf:true}],
      ['한\n', '🚀', {limit:12,bom:true,crlf:true}]
    ]) {
      const bytes = Buffer.byteLength(options.crlf ? body.replaceAll('\n','\r\n') : body) + (options.bom ? 3 : 0);
      await load('txt',body,{...options,bytes});
      await press('Control+End');
      await page.keyboard.insertText(last + 'x');
      assert.equal(await dirty(),false, 'Reject the entire oversized edit for ' + body);
      assert.deepEqual(await page.evaluate(() => messages.at(-1)), {type:'limit',value:true});
      await page.keyboard.insertText(last);
      assert.equal(await dirty(),true);
      assert.ok(await page.evaluate(() => messages.slice(-2).some(m => m.type === 'limit' && !m.value)));
      await page.keyboard.insertText('x');
      assert.equal(await snapshot(),body + last);
      await send({type:'finish',saved:false});
      await press('Control+z');
      assert.equal(await dirty(),false);
      await press('Control+y');
      await press('Control+a');
      await page.keyboard.insertText('나');
      assert.equal(await snapshot(),'나');
      await send({type:'finish',saved:false});
    }
    // A Korean composition replaces the same range several times before commit.
    const ime = await page.context().newCDPSession(page);
    for (const limit of [5,6]) {
      await load('txt','한',{limit});
      await press('Control+End');
      for (const text of ['ㄱ','그','글'])
        await ime.send('Input.imeSetComposition',{text,selectionStart:1,selectionEnd:1});
      await ime.send('Input.insertText',{text:'글'});
      assert.equal(await snapshot(),limit === 6 ? '한글' : '한');
      await send({type:'finish',saved:false});
    }
    await ime.detach();
    const preview = '설정 파일\nsensor target\nend';
    await load('txt',preview,{readOnly:true});
    await press('Control+g');
    assert.equal(await page.evaluate(() => messages.at(-1).type), 'goToLine');
    assert.deepEqual(await page.evaluate(() => remoteEditor.lines()), [1,3]);
    await send({type:'goToLine',line:3});
    assert.match(await page.locator('#cursor').innerText(), /Ln 3\s+·\s+Col 1/);
    await send({type:'goToLine',line:4});
    assert.deepEqual(await page.evaluate(() => remoteEditor.lines()), [3,3]);
    await page.locator('#cursor').click();
    assert.equal(await page.evaluate(() => messages.at(-1).type), 'goToLine');
    assert.equal(await dirty(),false);
    const content = page.locator('.cm-content');
    assert.equal(await content.getAttribute('contenteditable'),'false');
    assert.equal(await content.getAttribute('aria-readonly'),'true');
    const start = await page.evaluate(() => messages.length);
    await press('Control+End');
    await press('Backspace');
    await page.keyboard.insertText('추가');
    await press('Control+z');
    await press('Control+s');
    await page.evaluate(() => {
      const editor = CodeMirror.EditorView.findFromDOM(document.querySelector('.cm-content'));
      editor.dispatch({changes:{from:0,insert:'change'}});
    });
    assert.equal(await dirty(),false);
    assert.equal(await snapshot(),preview);
    await send({type:'finish',saved:false});
    assert.equal(await content.getAttribute('contenteditable'),'false');
    assert.deepEqual(await page.evaluate(i => messages.slice(i), start),[]);
    await press('Control+f');
    await field.fill('target');
    await press('Enter');
    await page.locator('.cm-searchMatch').first().waitFor();
    await press('Escape');
    assert.equal(await page.evaluate(() => window.getSelection().toString()),'target');
    await load('txt','small');
    await press('Control+End');
    await page.keyboard.insertText(' edit');
    assert.equal(await snapshot(),'small edit');
    await send({type:'finish',saved:false});
    await page.setViewportSize({width:290,height:210});
    await send({type:'theme',light:true});
    assert.equal(await gutterColor(),'rgb(255, 255, 255)');
    await send({type:'find'});
    assert.ok(await page.evaluate(() => document.body.scrollWidth <= innerWidth));
    assert.deepEqual(errors,[]);
    console.log('PASS editor modes, inert text, undo, save, lock, search, UTF-8 byte limits, Korean IME and narrow layout');
  } finally { await browser.close(); }
})().catch(e => { console.error(e); process.exitCode = 1; });

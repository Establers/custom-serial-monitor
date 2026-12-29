// Run with Playwright against the checked-in assets. No external network or live device.
const assert = require('node:assert/strict');
const path = require('node:path');
const { chromium } = require('playwright');

(async () => {
  const browser = await chromium.launch({headless:true, executablePath:process.env.CHROMIUM_PATH});
  try {
    const page = await browser.newPage({viewport:{width:880,height:500}});
    page.setDefaultTimeout(4500);
    const errors = [];
    page.on('pageerror', error => errors.push(error.message));
    page.on('console', msg => { if (msg.type() === 'error') errors.push(msg.text()); });
    await page.addInitScript(() => {
      window.sent = [];
      window.chrome.webview = {
        postMessage: message => sent.push(message),
        addEventListener: (_, listener) => { window.receive = data => listener({data}); }
      };
    });
    const root = path.resolve(__dirname,'../SerialMonitor.WinUI/Assets/xterm');
    await page.route('**/*', route => {
      const url = new URL(route.request().url());
      const file = path.resolve(root, '.' + url.pathname);
      if (url.origin === 'http://127.0.0.1' && file.startsWith(root + path.sep)) return route.fulfill({path:file});
      errors.push(url.href);
      return route.abort();
    });
    await page.goto('http://127.0.0.1/sftp-editor.html?ko');
    assert.equal(await page.evaluate(() => sent[0]?.type),'ready');
    assert.equal(await page.evaluate(() => Monaco.editor.getModels().length),0,'No document during warmup');
    const send = data => page.evaluate(data => receive(data),data);
    let id = 0, active;
    const select = target => { active = target; return send({type:'show',id:target,focus:true}); };
    const load = async (language,text,options={},keep=false) => {
      if (!keep && active) await send({type:'dispose',id:active});
      active = ++id;
      const bytes = Buffer.byteLength(options.crlf ? text.replaceAll('\n','\r\n') : text) + (options.bom ? 3 : 0);
      const ext = {python:'py',javascript:'js',typescript:'ts',rust:'rs',shell:'sh'};
      await send({type:'load',id,text,bytes,limit:1048575,focus:true,name:'app.'+(ext[language]||language),
        format:'UTF-8 · LF',lang:'ko-KR',labels:{line:'행',column:'열',goToLine:'행 이동'},...options});
      await page.waitForFunction(id=>sent.some(m=>m.type==='loaded' && m.id===id),id);
    };
    const text = () => page.evaluate(() => Monaco.editor.getEditors()[0].getModel().getValue());
    const dirty = () => page.evaluate(() => remoteEditor.dirty());
    const snapshot = () => page.evaluate(() => remoteEditor.snapshot());
    const press = key => page.keyboard.press(key);
    const finish = saved => send({type:'finish',id:active,saved});
    // Windows otherwise defaults to CRLF when there is no first newline to infer.
    const eol = () => page.evaluate(()=>Monaco.editor.getEditors()[0].getModel().getEOL());
    for (const body of ['', 'a', '한글', '\ufeffa', 'a\nb']) {
      await load('txt',body);
      await press('Control+End');
      await press('Enter');
      await page.keyboard.type('b');
      assert.equal(await snapshot(),body+'\nb','Internal LF for '+JSON.stringify(body));
      await finish(true);
      assert.equal(await dirty(),false);
    }
    // A previously saved CRLF file can now be a single line. The transferred
    // draft occupies exactly 12 bytes on disk including BOM and one CRLF.
    await load('txt','한글',{bom:true,crlf:true,limit:12});
    await press('Control+End');
    await press('Enter');
    await page.keyboard.type('b');
    const transfer = await page.evaluate(id => remoteEditor.transfer(id),active);
    assert.equal(transfer.draft,'한글\nb');
    await load('txt','한글',{bom:true,crlf:true,limit:12,transfer});
    assert.equal(await eol(),'\n');
    assert.equal(await snapshot(),'한글\nb');
    await finish(false);
    await press('Control+z');
    assert.equal(await text(),'한글');
    await press('Control+y');
    assert.equal(await text(),'한글\nb');
    await press('Control+End');
    await page.keyboard.type('x');
    assert.equal(await text(),'한글\nb','CRLF counted only once');
    for (const [language,body] of Object.entries({
      c:'#include <stdint.h>\nint port = 7; // 센서',cpp:'class Device { public: int value = 3; };',
      python:'def status():\n    return "ready"',javascript:'const port = 3;',typescript:'let port: number = 5;',
      java:'public class Data { int x = 0; }',rust:'fn main() { let value = 5; }',go:'package main\nfunc main() {}',
      json:'{"id":42,"name":"센서"}',html:'<script>window.executed=true</script>',shell:'echo "hello"',
      sql:'SELECT id FROM devices WHERE port = 7;',yaml:'enabled: true\nname: device'
    })) {
      await load(language,body);
      await page.waitForFunction(() => new Set(Array.from(document.querySelectorAll('.view-line span[class*="mtk"]'),
        s=>getComputedStyle(s).color)).size>1).catch(e=>{throw Error(language+': '+e.message)});
      assert.equal(await text(),body);
      assert.equal(await dirty(),false);
      assert.equal(await page.evaluate(()=>Monaco.editor.getModels().length),1);
    }
    assert.equal(await page.evaluate(()=>window.executed),undefined);
    const currentLanguage = () => page.evaluate(() => Monaco.editor.getEditors()[0].getModel().getLanguageId());
    for (const [name,expected,body=''] of [
      ['board.c','c'], ['pins.H','c'], ['server.hpp','cpp'], ['sketch.ino','cpp'],
      ['app.jsx','javascript'], ['app.tsx','typescript'], ['main.rs','rust'], ['sensor.Py','python'],
      ['app.java','java'], ['build.gradle.kts','kotlin'], ['api.cs','csharp'], ['readme.md','markdown'],
      ['config.json','json'], ['app.php','php'], ['startup.ps1','powershell'], ['.bashrc','shell'],
      ['Dockerfile','dockerfile'], ['config.cfg','ini'], ['device.yml','yaml'], ['module.sv','systemverilog'],
      ['start','shell','#!/bin/sh'], ['run','python','#!/usr/bin/env python3 -u'], ['query.sql','sql'],
      ['sample.vhd','plaintext'], ['Makefile','plaintext'], ['notes.txt','plaintext'], ['boot.log','plaintext'],
      ['main.c.bak','plaintext'], ['random.unknown','plaintext']
    ]) {
      await load('txt',body,{name});
      assert.equal(await currentLanguage(),expected,name);
    }
    await load('c','int value = 12;',{plainText:true});
    assert.equal(await currentLanguage(),'plaintext');
    const sample='int baud = 115200;\n// sensor\n';
    await load('c',sample);
    await send({type:'goToLine',id:active,line:2});
    assert.deepEqual(await page.evaluate(()=>remoteEditor.lines()),[2,3]);
    const first = id;
    await load('python','print("new")',{},true);
    assert.equal(await page.evaluate(()=>Monaco.editor.getModels().length),2);
    const second = id;
    await page.keyboard.type('xyz');
    await select(first);
    assert.equal(await page.evaluate(id=>remoteEditor.dirty(id),second),true);
    assert.equal(await text(),sample);
    assert.deepEqual(await page.evaluate(()=>remoteEditor.lines()),[2,3]);
    await press('Control+Home');
    await page.keyboard.type('//');
    assert.ok(await dirty());
    await press('Control+s');
    assert.deepEqual(await page.evaluate(()=>sent.at(-1)),{type:'save',id:first});
    assert.equal(await snapshot(),'//'+sample);
    await page.keyboard.insertText('blocked');
    assert.equal(await text(),'//'+sample);
    await select(second);
    await send({type:'finish',id:first,saved:true});
    assert.equal(await dirty(),true,'A late save only unlocks its own model');
    assert.equal(await text(),'xyzprint("new")');
    await press('Control+z');
    assert.equal(await dirty(),false);
    await select(first);
    assert.equal(await text(),'//'+sample);
    assert.equal(await dirty(),false);
    await send({type:'dispose',id:second});
    assert.equal(await page.evaluate(()=>Monaco.editor.getModels().length),1);
    await press('Control+z');
    assert.equal(await text(),sample);
    assert.ok(await dirty());
    await press('Control+y');
    assert.equal(await dirty(),false);
    await press('Control+g');
    assert.deepEqual(await page.evaluate(()=>sent.at(-1)),{type:'goToLine',id:first});
    await press('Control+f');
    const field=page.locator('.find-widget .find-part input, .find-widget .find-part textarea').first();
    await field.fill('sensor');
    await press('Enter');
    await page.waitForFunction(()=>{const e=Monaco.editor.getEditors()[0];return e.getModel().getValueInRange(e.getSelection())==='sensor'});
    await press('Escape');
    await send({type:'theme',light:true});
    await page.locator('.monaco-editor.vs').first().waitFor();
    await send({type:'theme',light:false});
    await load('json','{"name":1}',{readOnly:true});
    await page.keyboard.insertText('blocked');
    await press('Control+s');
    assert.equal(await text(),'{"name":1}');
    assert.equal(await dirty(),false);
    assert.equal(await page.evaluate(()=>sent.at(-1).type),'loaded');
    for(const [body,last,options] of [
      ['한','글',{limit:6}], ['abc','😀',{limit:7}], ['a\n','b',{limit:4,crlf:true}],
      ['한\n','🚀',{limit:12,bom:true,crlf:true}], ['\ufeffa','b',{limit:5}]
    ]) {
      await load('c',body,options);
      await press('Control+End');
      await page.keyboard.insertText(last+'x');
      assert.equal(await text(),body);
      assert.deepEqual(await page.evaluate(()=>sent.at(-1)),{type:'limit',id,value:true});
      await page.keyboard.insertText(last);
      assert.equal(await snapshot(),body+last);
      await finish(false);
      await press('Control+z');
      assert.equal(await text(),body);
      await press('Control+y');
      assert.equal(await text(),body+last);
    }
    const ime=await page.context().newCDPSession(page);
    for(const limit of [5,6]) {
      await load('c','한',{limit});
      await press('Control+End');
      for(const s of ['ㄱ','그','글']) await ime.send('Input.imeSetComposition',{text:s,selectionStart:1,selectionEnd:1});
      await ime.send('Input.insertText',{text:'글'});
      assert.equal(await text(),limit===6?'한글':'한');
    }
    // Reject even a single keystroke before it can replace an existing redo
    // entry. Check the version because undoing a rejected edit looks identical.
    const version = () => page.evaluate(()=>Monaco.editor.getEditors()[0].getModel().getVersionId());
    const full = 'a'.repeat(1048574);
    await load('txt',full);
    await press('Control+End');
    await page.keyboard.type('b');
    const atLimit = await version();
    await page.keyboard.type('c');
    assert.equal(await version(),atLimit,'A rejected key must not mutate the model');
    assert.deepEqual(await page.evaluate(()=>sent.at(-1)),{type:'limit',id,value:true});
    await press('Control+y');
    assert.equal(await version(),atLimit,'Redo cannot replay rejected input');
    await press('Control+z');
    assert.equal(await text(),full);
    await press('Control+y');
    assert.equal(await text(),full+'b');
    await press('Backspace');
    await press('Control+z');
    const beforeRejectedKey = await version();
    await page.keyboard.type('d');
    assert.equal(await version(),beforeRejectedKey);
    await press('Control+y');
    assert.equal(await text(),full,'Redo still deletes the last character');
    await load('txt','한\nx',{limit:9,bom:true,crlf:true});
    await press('Control+End');
    await press('Shift+ArrowLeft');
    await page.keyboard.type('z');
    assert.equal(await text(),'한\nz','Replacing a selection still fits at the byte limit');
    await load('c','1234',{limit:6});
    await press('Control+End');
    await page.keyboard.type('()');
    assert.equal(await text(),'1234()');
    assert.equal(await page.evaluate(()=>Monaco.editor.getEditors()[0].getPosition().column),7,
      'At the limit, typing an auto-inserted closing bracket still moves past it');
    // IME and Enter can bypass insertText. A rejected action must not trap
    // redo, including after undoing and redoing an earlier valid change.
    for (const input of ['ime','enter']) {
      await load('txt','abc',{limit:4});
      await press('Control+End');
      await page.keyboard.type('d');
      if (input === 'ime') {
        await ime.send('Input.imeSetComposition',{text:'ㅎ',selectionStart:1,selectionEnd:1});
        await ime.send('Input.insertText',{text:'한'});
      } else await press('Enter');
      assert.equal(await text(),'abcd');
      const rejected = await version();
      await press('Control+y');
      assert.equal(await version(),rejected,input);
      await press('Control+z');
      assert.equal(await text(),'abc');
      await press('Control+y');
      assert.equal(await text(),'abcd');
      const restored = await version();
      await press('Control+Shift+z');
      assert.equal(await version(),restored,input);
      await press('Backspace');
      await press('Control+z');
      await press('Control+y');
      assert.equal(await text(),'abc','A new valid change replaces the rejected redo');
    }
    await ime.detach();
    // Force the setValue recovery path on a fresh single-line model.
    await load('txt','a',{limit:3});
    await page.evaluate(()=>Monaco.editor.getEditors()[0].trigger('keyboard','paste',
      {text:'too long',pasteOnNewLine:false}));
    assert.equal(await text(),'a');
    assert.equal(await eol(),'\n','Rollback keeps internal LF');
    await press('Control+End');
    await press('Enter');
    await page.keyboard.type('b');
    assert.equal(await snapshot(),'a\nb');
    await finish(false);
    // A rejected paste must never enter the model, not even briefly. In
    // particular, Monaco must still be able to redo the previous valid edit.
    const paste = value => page.evaluate(value => {
      const clipboardData = new DataTransfer();
      clipboardData.setData('text/plain',value);
      document.activeElement.dispatchEvent(new ClipboardEvent('paste',
        {bubbles:true,cancelable:true,clipboardData}));
    },value);
    await load('txt','// ');
    await press('Control+End');
    await page.keyboard.type('ok');
    await press('Control+z');
    const before = await version();
    await paste('한'.repeat(350000));
    assert.equal(await version(),before,'Oversized paste never reaches the undo stack');
    assert.deepEqual(await page.evaluate(()=>sent.at(-1)),{type:'limit',id,value:true});
    await press('Control+y');
    assert.equal(await text(),'// ok');
    // A programmatic command can bypass the browser clipboard event.
    await load('c','\ufeffx\ny');
    await press('Control+End');
    await page.evaluate(() => Monaco.editor.getEditors()[0].trigger('keyboard','paste',
      {text:'한'.repeat(350000),pasteOnNewLine:false}));
    assert.equal(await text(),'\ufeffx\ny');
    assert.deepEqual(await page.evaluate(()=>remoteEditor.lines()),[2,2]);
    assert.equal(await page.evaluate(()=>Monaco.editor.getEditors()[0].getPosition().column),2);
    assert.equal(await page.evaluate(()=>Monaco.editor.getEditors()[0].getModel().canRedo()),false,
      'A rejected command on a fresh model must not retain a large redo entry');
    await load('txt','old\n',{limit:12,bom:true,crlf:true});
    await press('Control+a');
    await paste('한글\r\nx!');
    assert.equal(await text(),'old\n');
    await paste('한글\r\nx');
    assert.equal(await text(),'한글\nx');
    await press('Control+z');
    assert.equal(await text(),'old\n');
    await load('txt','aa\nbb',{limit:11});
    await page.evaluate(()=>Monaco.editor.getEditors()[0].setSelections([
      new Monaco.Selection(1,1,1,1), new Monaco.Selection(2,1,2,1)]));
    const beforeMultiple = await version();
    await paste('한글');
    assert.equal(await version(),beforeMultiple);
    await paste('한\n글');
    assert.equal(await text(),'한aa\n글bb','Monaco can distribute a paste across cursors');
    await load('c','한글\n🙂\n',{bom:true,crlf:true,limit:24});
    await page.evaluate(()=>Monaco.editor.getEditors()[0].setSelections([
      new Monaco.Selection(1,1,1,1), new Monaco.Selection(2,1,2,1)]));
    await page.keyboard.insertText('한글');
    assert.equal(await text(),'한글\n🙂\n','Multiple cursors must fit as one edit');
    await load('javascript','let n=1;'+'n+=2;n=n%3;'.repeat(80000));
    await press('Control+End');
    await page.keyboard.type('z');
    assert.ok((await text()).endsWith(';z'));
    await press('Control+z');
    assert.equal(await dirty(),false);
    await load('javascript','const ready = true;\n'.repeat(40000));
    assert.ok(await page.locator('.view-line').count()<300);
    await press('Control+End');
    await page.keyboard.insertText('한글');
    assert.ok((await text()).endsWith('한글'));
    await page.keyboard.insertText('한'.repeat(100000));
    assert.ok((await text()).endsWith('한글'));
    assert.deepEqual(errors,[]);
    console.log('PASS Monaco offline languages, view state, search, save, undo, read-only, UTF-8 limits and Korean IME');
  } finally { await browser.close(); }
})().catch(err=>{console.error(err);process.exitCode=1;});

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
    await page.route('**/*', async route => {
      const url = new URL(route.request().url());
      // The editor used to cache fallback metrics before the bundled face loaded.
      if (url.pathname.endsWith('.woff2')) await new Promise(resolve=>setTimeout(resolve,180));
      const file = path.resolve(root, '.' + url.pathname);
      if (url.origin === 'http://127.0.0.1' && file.startsWith(root + path.sep)) return route.fulfill({path:file});
      errors.push(url.href);
      return route.abort();
    });
    await page.goto('http://127.0.0.1/sftp-editor.html?ko');
    await page.waitForFunction(()=>sent.length>0);
    assert.equal(await page.evaluate(() => sent[0]?.type),'ready');
    assert.equal(await page.evaluate(() => Monaco.editor.getModels().length),0,'No document during warmup');
    const send = data => page.evaluate(data => receive(data),data);
    let id = 0, active;
    const select = target => { active = target; return send({type:'show',id:target,focus:true}); };
    const load = async (language,text,options={},keep=false) => {
      if (!keep && active) await send({type:'dispose',id:active});
      active = ++id;
      const ext = {python:'py',javascript:'js',typescript:'ts',rust:'rs',shell:'sh'};
      await send({type:'load',id,text,limit:8*1024*1024-1,focus:true,name:'app.'+(ext[language]||language),
        format:'UTF-8 · LF',lang:'ko-KR',labels:{line:'행',column:'열',goToLine:'행 이동'},...options});
      await page.waitForFunction(id=>sent.some(m=>m.type==='loaded' && m.id===id),id);
    };
    const text = () => page.evaluate(() => Monaco.editor.getEditors()[0].getModel().getValue());
    const dirty = () => page.evaluate(() => remoteEditor.dirty());
    const snapshot = () => page.evaluate(() => remoteEditor.snapshot());
    const press = key => page.keyboard.press(key);
    const finish = saved => send({type:'finish',id:active,saved});
    const waitLimit = value => page.waitForFunction(({id,value}) =>
      sent.findLast(m=>m.type==='limit' && m.id===id)?.value===value,{id:active,value});
    // Mixed files stay LF inside Monaco. Only the save/transfer message
    // carries the per-break CRLF (C) and LF (L) markers.
    const mixed = {mixedEndings:'CLC', crlf:true, format:'UTF-8 · LF + CRLF',limit:12};
    await load('txt','a\nb\nc\nd',mixed);
    assert.deepEqual(await snapshot(),['a\nb\nc\nd','CLC']);
    await finish(false);
    await press('End');
    await page.keyboard.type('x');
    assert.deepEqual(await snapshot(),['ax\nb\nc\nd','CLC']);
    await finish(false);
    await page.evaluate(()=>Monaco.editor.getEditors()[0].setPosition({lineNumber:2,column:2}));
    await press('Enter');
    assert.deepEqual(await snapshot(),['ax\nb\n\nc\nd','CCLC']);
    await finish(false);
    await page.keyboard.type('!');
    await waitLimit(true);
    await press('Backspace');
    await waitLimit(false);
    const mixedTransfer = await page.evaluate(id=>remoteEditor.transfer(id),active);
    await load('txt','a\nb\nc\nd',{...mixed,transfer:mixedTransfer});
    assert.deepEqual(await snapshot(),['ax\nb\n\nc\nd','CCLC']);
    await finish(true);
    await press('Control+z');
    assert.deepEqual(await snapshot(),['a\nb\nc\nd','CLC'],'Undo across save restores the original separators');
    await finish(false);
    await press('Control+y');
    assert.deepEqual(await snapshot(),['ax\nb\n\nc\nd','CCLC']);
    await finish(false);
    await load('txt','a\nb\nc\nd',{mixedEndings:'LCC',crlf:true});
    await page.keyboard.type('u');
    await press('End');
    await press('Delete');
    assert.deepEqual(await snapshot(),['uab\nc\nd','CC']);
    await finish(false);
    await press('Control+z');
    assert.deepEqual(await snapshot(),['ua\nb\nc\nd','LCC'],'A partial undo must restore the deleted LF');
    await finish(true);
    await press('Control+y');
    assert.deepEqual(await snapshot(),['uab\nc\nd','CC']);
    await finish(false);
    await press('Control+z');
    await press('Control+Home');
    await press('Enter');
    assert.deepEqual(await snapshot(),['\nua\nb\nc\nd','CLCC'],'Editing after undo drops the old redo branch');
    await finish(false);
    await load('txt','a\nb\nc\nd',{mixedEndings:'CLC',crlf:true});
    await page.evaluate(()=>{
      const view = Monaco.editor.getEditors()[0];
      view.setSelections([new Monaco.Selection(1,2,1,2), new Monaco.Selection(3,2,3,2)]);
    });
    await press('Enter');
    assert.deepEqual(await snapshot(),['a\n\nb\nc\n\nd','CCLCC'],'Multi-cursor changes use pre-edit ranges');
    await finish(false);
    // Evict old separator records, then traverse both ends of the native undo stack.
    await load('txt','a\nb\nc',{mixedEndings:'CL'});
    await page.evaluate(()=>{
      const v = Monaco.editor.getEditors()[0];
      for (let i=0;i<160;i++) {
        v.executeEdits('test',[{range:new Monaco.Range(1,1,1,1),text:'\n'}]);
        v.pushUndoStop();
      }
      for (let i=0;i<160;i++) v.trigger('keyboard','undo');
    });
    assert.deepEqual(await snapshot(),['a\nb\nc','CL']);
    await finish(false);
    await page.evaluate(()=>{
      const v = Monaco.editor.getEditors()[0];
      for (let i=0;i<160;i++) v.trigger('keyboard','redo');
    });
    assert.deepEqual(await snapshot(),['\n'.repeat(160)+'a\nb\nc','L'.repeat(160)+'CL']);
    await finish(false);
    await load('txt','한\n글\n',{mixedEndings:'CL',codePage:949,limit:8});
    await press('End');
    await press('Enter');
    assert.deepEqual(await snapshot(),['한\n\n글\n','LCL']);
    await finish(false);
    await load('txt','a\nb\n',{mixedEndings:'CL',codePage:1201,bom:true,limit:12});
    assert.deepEqual(await snapshot(),['a\nb\n','CL']);
    await finish(false);
    await press('Enter');
    assert.equal(await snapshot(),false,'Account for UTF-16 CR bytes in mixed files');
    await finish(false);
    const sampleLine = 'AbcdefgABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789';
    const checkCaret = async body => {
      await load('txt',body);
      await press('Control+End');
      const hit = await page.evaluate(async ()=>{
        await document.fonts.ready;
        await new Promise(done=>requestAnimationFrame(()=>requestAnimationFrame(done)));
        const range = document.createRange();
        range.selectNodeContents(document.querySelector('.view-line'));
        const line = range.getBoundingClientRect();
        const caret = document.querySelector('.cursors-layer .cursor').getBoundingClientRect();
        return {dx:caret.left-line.right,x:line.right-1,y:line.top+line.height/2};
      });
      assert.ok(Math.abs(hit.dx)<=2,'Caret drift '+hit.dx+' px for '+body);
      await press('Home');
      await page.mouse.click(hit.x,hit.y);
      await page.keyboard.type('x');
      assert.equal(await text(),body+'x');
    };
    await checkCaret(sampleLine);
    await checkCaret('Abcdefg');
    await checkCaret('한글! Abcdefg!?');
    await page.locator('#larger').click();
    const size = () => page.evaluate(()=>Monaco.editor.getEditors()[0].getRawOptions().fontSize);
    assert.equal(await size(),14);
    await checkCaret(sampleLine);
    await page.keyboard.down('Control');
    await page.mouse.wheel(0,-120);
    await page.keyboard.up('Control');
    await page.waitForFunction(()=>document.querySelector('#font-size').textContent==='15px');
    await checkCaret('Abcdefg! 한글 Abcdefg');
    await page.locator('#smaller').click();
    assert.equal(await size(),14);
    await page.locator('#font-size').click();
    assert.equal(await size(),13);
    await checkCaret(sampleLine);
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
    assert.equal(await text(),'한글\nbx');
    await waitLimit(true);
    const oversized = await page.evaluate(id=>remoteEditor.transfer(id),active);
    await load('txt','한글',{bom:true,crlf:true,limit:12,transfer:oversized});
    await waitLimit(true);
    assert.equal(await page.evaluate(id=>remoteEditor.lockForReload(id),active),true);
    await finish(false);
    assert.equal(await snapshot(),false,'Oversized transferred draft cannot be saved');
    await finish(false);
    await press('Control+z');
    await waitLimit(false);
    assert.equal(await dirty(),false);
    assert.equal(await text(),'한글');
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
      ['한\n','🚀',{limit:12,bom:true,crlf:true}], ['\ufeffa','b',{limit:5}],
      ['한\n','글',{limit:6,codePage:949,crlf:true}],
      ['한\n','🚀',{limit:12,codePage:1200,bom:true,crlf:true}],
      ['a\n','글',{limit:8,codePage:1201,bom:true}]
    ]) {
      await load('c',body,options);
      await press('Control+End');
      await page.keyboard.insertText(last+'x');
      assert.equal(await text(),body+last+'x');
      assert.equal(await snapshot(),false,'Save checks bytes even before the delayed warning');
      await finish(false);
      await waitLimit(true);
      await press('Backspace');
      assert.equal(await snapshot(),body+last);
      await finish(false);
      await waitLimit(false);
    }
    const ime=await page.context().newCDPSession(page);
    for(const limit of [5,6]) {
      await load('c','한',{limit});
      await press('Control+End');
      for(const s of ['ㄱ','그','글']) await ime.send('Input.imeSetComposition',{text:s,selectionStart:1,selectionEnd:1});
      await ime.send('Input.insertText',{text:'글'});
      assert.equal(await text(),'한글');
      assert.equal(await snapshot(),limit===6?'한글':false);
      await finish(false);
    }
    await ime.detach();
    const maxBytes = 8 * 1024 * 1024;
    const full = ('a'.repeat(127)+'\n').repeat(maxBytes/128).slice(0,-2);
    await load('txt',full);
    await press('Control+End');
    await page.keyboard.type('bc');
    await waitLimit(true);
    assert.equal(await snapshot(),false,'Exactly 8 MiB cannot be saved');
    await finish(false);
    await page.keyboard.type('d');
    assert.ok(await page.evaluate(()=>Monaco.editor.getEditors()[0].getModel().getValue().endsWith('bcd')));
    await press('Backspace');
    await press('Backspace');
    await waitLimit(false);
    assert.equal(await page.evaluate(()=>remoteEditor.snapshot().length),maxBytes-1);
    await finish(true);
    assert.equal(await dirty(),false);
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
    // A split can dispose the source model before its deferred size check.
    await load('txt','abcd',{limit:4});
    assert.deepEqual(await page.evaluate(id=>{
      const view = Monaco.editor.getEditors()[0];
      view.trigger('keyboard','paste',{text:'x',pasteOnNewLine:false});
      view.trigger('keyboard','undo');
      return [remoteEditor.transfer(id).draft, sent.filter(m=>m.id===id && m.type==='limit').map(m=>m.value)];
    },active),[null,[true,false]],'Undoing to the saved text clears the warning before a split');
    await load('txt','a',{limit:3});
    await press('Control+End');
    await page.evaluate(()=>Monaco.editor.getEditors()[0].trigger('keyboard','paste',
      {text:'too long',pasteOnNewLine:false}));
    assert.equal(await text(),'atoo long');
    await waitLimit(true);
    await press('Control+z');
    await waitLimit(false);
    assert.equal(await text(),'a');
    assert.equal(await eol(),'\n','Undo keeps internal LF');
    await press('Control+y');
    assert.equal(await text(),'atoo long');
    await press('Control+z');
    await press('Control+End');
    await press('Enter');
    await page.keyboard.type('b');
    assert.equal(await snapshot(),'a\nb');
    await finish(false);
    const paste = value => page.evaluate(value => {
      const clipboardData = new DataTransfer();
      clipboardData.setData('text/plain',typeof value==='number' ? 'x'.repeat(value) : value);
      document.activeElement.dispatchEvent(new ClipboardEvent('paste',
        {bubbles:true,cancelable:true,clipboardData}));
    },value);
    await load('txt','// ');
    await press('Control+End');
    await page.keyboard.type('ok');
    await press('Control+z');
    await paste(2*maxBytes+1);
    assert.equal(await text(),'// ','Abnormally large clipboard input is skipped before it reaches Monaco');
    assert.equal(await page.evaluate(()=>sent.at(-1).type),'pasteLimit');
    await press('Control+y');
    assert.equal(await text(),'// ok');
    await waitLimit(false);
    await load('txt','old\n',{limit:12,bom:true,crlf:true});
    await press('Control+a');
    await paste('한글\r\nx!');
    assert.equal(await text(),'한글\nx!');
    await waitLimit(true);
    await press('Control+z');
    assert.equal(await text(),'old\n');
    await waitLimit(false);
    await press('Control+y');
    assert.equal(await text(),'한글\nx!');
    await press('Control+End');
    await press('Backspace');
    assert.equal(await snapshot(),'한글\nx');
    await finish(false);
    const twoCursors = () => page.evaluate(()=>Monaco.editor.getEditors()[0].setSelections([
      new Monaco.Selection(1,1,1,1), new Monaco.Selection(2,1,2,1)]));
    await load('txt','aa\nbb',{limit:11});
    await twoCursors();
    await paste('한글');
    assert.equal(await text(),'한글aa\n한글bb');
    await waitLimit(true);
    await press('Control+z');
    await waitLimit(false);
    await twoCursors();
    await paste('한\n글');
    assert.equal(await snapshot(),'한aa\n글bb','Monaco distributes the paste across cursors');
    await finish(false);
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
    await paste('한'.repeat(100000));
    assert.ok((await text()).endsWith('한글'+'한'.repeat(100000)),'Pasting past the old 1 MiB limit succeeds');
    assert.ok(await snapshot());
    await finish(true);
    assert.deepEqual(errors,[]);
    console.log('PASS Monaco offline languages, view state, search, save, undo, read-only, UTF-8 limits and Korean IME');
  } finally { await browser.close(); }
})().catch(err=>{console.error(err);process.exitCode=1;});

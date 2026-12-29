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
    // Use real files' idioms: markup must stay inert, and styles must not
    // disappear or become part of the saved text after an edit or reload.
    const samples = {
      c: '#include <stdint.h>\nint main(void) { return 42; } // 한글',
      cpp: 'class Device { public: int port = 3; };',
      csharp: 'public class Sensor { string name = "uart"; }',
      java: 'public class Sensor { int port = 12; }',
      kotlin: 'fun status() = "ready"', scala: 'val name = "sensor"',
      swift: 'let port = 9600 // serial', dart: 'void main() { print("OK"); }',
      objectiveC: '@interface Board : NSObject\n@end', objectiveCpp: 'int sample = 13;',
      python: 'def read(port):\n    return "센서" # note',
      js: 'const read = () => "OK";', jsx: 'const card = <span title="OK" />;',
      ts: 'let value: number = 4;', tsx: 'const card: JSX.Element = <b>{42}</b>;',
      go: 'package main\nfunc run() { return }', rust: 'fn main() { let baud = 9600; }',
      ruby: 'def read\n  puts "ready"\nend', php: '<?php echo "ready"; ?>',
      lua: 'local baud = 115200', perl: 'my $port = "COM3";',
      r: 'value <- function(x) x + 42', julia: 'function read()\n  return 42\nend',
      groovy: 'def value = "sensor"', haskell: 'module Sensor where\nx = 2',
      fSharp: 'let sensor = 42', vb: 'Dim port As Integer = 42',
      html: '<section><script>window.executed=true</script></section>',
      xml: '<sensor name="adc"/>', css: '.card { color: #036; }',
      sCSS: '$value: #fff;', less: '@value: #fff;', sass: '$color: #fff',
      markdown: '# Device\n**firmware**', yaml: 'baud: 115200\nactive: true',
      toml: '[device]\nport = "COM3"', sql: 'SELECT id FROM sensors WHERE id = 42;',
      powerShell: '$baud = 115200 # serial', dockerFile: 'FROM alpine\nRUN echo ready',
      cmake: 'set(BOARD "nucleo")', make: 'CC := gcc\nmain: main.c\n\t$(CC) -o $@ $<', nginx: 'server { listen 80; }',
      protobuf: 'message Board { string name = 1; }', diff: '+added line\n-removed line',
      gas: '.text\nmov %rax, %rbx', shader: 'void main() { float x = 1.0; }',
      gasArm: '.text\nmov r0, #42', octave: 'function y = square(x)\ny = x^2;\nend',
      batch: '@echo off\nREM compile\nset "BAUD=115200"',
      verilog: 'module test; initial begin end endmodule', vhdl: 'entity uart is end uart;',
      tcl: 'set baud 9600; # port'
    };
    for (const [kind, text] of Object.entries(samples)) {
      await load(kind, text);
      const colors = await page.locator('.cm-line span').evaluateAll(nodes =>
        nodes.filter(el => getComputedStyle(el).color !== getComputedStyle(el.closest('.cm-line')).color)
          .map(el => getComputedStyle(el).color));
      assert.ok(colors.length, 'No syntax colors for ' + kind);
      assert.equal(await snapshot(), text, kind);
      assert.equal(await dirty(), false, kind);
    }
    assert.equal(await page.evaluate(() => window.executed),undefined);
    await load('python','def read():\n    return 42 # 온도\n');
    const tokenColor = token => page.locator('.cm-line span').evaluateAll((nodes, token) =>
      getComputedStyle(nodes.find(n => n.textContent === token)).color, token);
    const palette = async () => Promise.all(['def', '42', '# 온도'].map(tokenColor));
    const dark = await palette();
    assert.equal(new Set(dark).size,3);
    await send({type:'theme',light:true});
    const light = await palette();
    assert.equal(new Set(light).size,3);
    assert.ok(light.every((color, i) => color !== dark[i]));
    await press('Control+End');
    await page.keyboard.insertText('print("ready")');
    assert.ok(await tokenColor('"ready"'));
    await press('Control+z');
    assert.equal(await dirty(),false);
    await send({type:'theme',light:false});
    await load('cpp',samples.cpp,{readOnly:true});
    assert.ok(await page.locator('.cm-line span').count());
    await page.keyboard.insertText('ignored');
    assert.equal(await snapshot(),samples.cpp);
    await load('txt',samples.cpp);
    assert.equal(await page.locator('.cm-line span').count(),0,'No residual source colors in plain text');
    for (const [kind,text] of Object.entries({json:'{"name":"한글"}',ini:'[board]\nname=sample',
      sh:'#!/bin/sh\necho hello',log:'INFO ready\nERROR test'})) {
      await load(kind,text);
      assert.equal(await snapshot(),text);
      assert.equal(await dirty(),false);
      await page.locator('.cm-line span').first().waitFor();
    }
    // Assert which parser runs, not wall-clock timings that vary across machines.
    const limit = 1048575;
    const styled = () => page.locator('.cm-line span').evaluateAll(nodes =>
      nodes.some(el => getComputedStyle(el).color !== getComputedStyle(el.closest('.cm-line')).color));
    const status = () => page.locator('#format').textContent();
    const ligatures = () => page.locator('.cm-content').evaluate(el => getComputedStyle(el).fontVariantLigatures);
    const fullParser = name => page.evaluate(name => CodeMirror[name].isActiveAt(
      CodeMirror.EditorView.findFromDOM(document.querySelector('.cm-content')).state, 0), name);
    for (const [kind, small, parser] of [
      ['js', samples.js, 'javascriptLanguage'], ['ts', samples.ts, 'typescriptLanguage'],
      ['json', '{"name":"sensor","id":1}', 'jsonLanguage']
    ]) {
      await load(kind,small,{limit});
      assert.ok(await fullParser(parser));
      const body = kind === 'json' ? '[\n' + (small+',\n').repeat(9000) + '{}]' : (small+'\n').repeat(9000);
      await load(kind,body,{limit});
      assert.equal(await fullParser(parser),false,kind);
      assert.ok(await styled(),kind);
      await press('Control+End');
      await page.keyboard.insertText(' ');
      assert.equal(await snapshot(),body+' ');
      await send({type:'finish',saved:false});
      await press('Control+z');
      assert.equal(await dirty(),false);
    }
    const dense = 'n+=2;n=n%3;'.repeat(25000);
    for (const [kind, body, readOnly] of [
      ['js',dense,false], ['json','['+'123,456,'.repeat(150000)+'0]',true],
      ['c',('int x = 1;'.repeat(40)+'\n').repeat(100),false],
      ['markdown','# Device\n\n'+'word word word\n'.repeat(12000),false]
    ]) {
      await load(kind,body,{limit,readOnly});
      assert.match(await status(),/Highlighting skipped/);
      assert.equal(await ligatures(),'none');
      assert.equal(await styled(),false,kind);
      assert.equal(await dirty(),false);
      assert.equal(await snapshot(),body);
    }
    // Pasting, deleting a newline, undo, redo and reload must switch the
    // language in the same edit, without losing selection or changing bytes.
    const insert = text => page.evaluate(text => {
      const v = CodeMirror.EditorView.findFromDOM(document.querySelector('.cm-content'));
      v.dispatch({...v.state.replaceSelection(text), userEvent:'input.paste'});
    }, text);
    await load('js',samples.js,{limit});
    await insert('x'.repeat(limit));
    assert.ok(await fullParser('javascriptLanguage'));
    assert.equal(await dirty(),false);
    await insert(dense);
    assert.match(await status(),/Highlighting skipped/);
    assert.equal(await fullParser('javascriptLanguage'),false);
    assert.deepEqual(await page.evaluate(() => remoteEditor.lines()), [1,1]);
    assert.match(await page.locator('#cursor').innerText(), new RegExp('Col ' + (dense.length+1) + '$'));
    assert.equal(await snapshot(),dense+samples.js);
    await send({type:'finish',saved:false});
    await press('Control+z');
    assert.equal(await dirty(),false);
    assert.ok(await fullParser('javascriptLanguage'));
    assert.notEqual(await ligatures(),'none');
    assert.equal(await status(),'UTF-8 · LF');
    assert.ok(await styled());
    await press('Control+y');
    assert.match(await status(),/Highlighting skipped/);
    assert.equal(await snapshot(),dense+samples.js);
    const split = 'const n=1;'+' '.repeat(4100)+'\n'.repeat(48)+' '.repeat(4100)+'let m=2;';
    await load('js',split,{limit});
    assert.ok(await fullParser('javascriptLanguage'));
    await send({type:'goToLine',line:2});
    await press('Backspace');
    assert.match(await status(),/Highlighting skipped/);
    await press('Control+z');
    assert.ok(await fullParser('javascriptLanguage'));
    assert.equal(await snapshot(),split);
    await load('markdown',('# Device\n\n'+('sensor value\n').repeat(100)+'\n').repeat(150),{limit});
    assert.ok(await styled(),'Separate Markdown paragraphs stay highlighted');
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

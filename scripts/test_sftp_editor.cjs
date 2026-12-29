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
        addEventListener: (type,listener) => {
          if (type === 'message') window.receive = data => listener({data});
          if (type === 'sharedbufferreceived') window.receiveBuffer = listener;
        },
        releaseBuffer: buffer => window.released.push(buffer)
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
        format:'UTF-8',lang:'ko-KR',labels:{line:'행',column:'열',goToLine:'행 이동',
          wordWrap:'자동 줄 바꿈',minimap:'미니맵 표시 전환',whitespace:'공백 문자 표시 전환'},...options});
      await page.waitForFunction(id=>sent.some(m=>m.type==='loaded' && m.id===id),id);
    };
    const text = () => page.evaluate(() => Monaco.editor.getEditors()[0].getModel().getValue(Monaco.editor.EndOfLinePreference.LF));
    const dirty = () => page.evaluate(() => remoteEditor.dirty());
    const takeSnapshot = () => page.evaluate(() => remoteEditor.snapshot());
    const snapshot = async () => { const result = await takeSnapshot(); return result?.text ?? result; };
    const press = key => page.keyboard.press(key);
    const finish = saved => send({type:'finish',id:active,saved});
    const waitLimit = value => page.waitForFunction(({id,value}) =>
      sent.findLast(m=>m.type==='limit' && m.id===id)?.value===value,{id:active,value});
    const eol = () => page.evaluate(()=>Monaco.editor.getEditors()[0].getModel().getEOL());
    const picker = page.locator('#eol');
    const selectEol = value => picker.selectOption(value);
    const openMenu = async key => {
      if (key) await press(key);
      else await page.mouse.click(79,19,{button:'right'});
      const menu = await page.evaluate(()=>sent.at(-1));
      assert.equal(menu.type,'contextMenuRequested');
      assert.equal(menu.id,active);
      assert.equal(await page.locator('[role=menu]').count(),0,'No second Monaco popup');
      return menu;
    };
    const invoke = ({id,request},action,text) => action === 'paste'
      ? send({type:'contextMenuResult',id,request,action,text})
      : page.evaluate(command=>remoteEditor.runMenu(command),{id,request,action});
    await load('txt','item item');
    await page.evaluate(()=>Monaco.editor.getEditors()[0].setSelection(new Monaco.Selection(1,1,1,5)));
    const firstMenu = await openMenu();
    assert.equal(firstMenu.changeAll,'모든 항목 변경');
    await invoke(firstMenu,'changeAll');
    assert.equal(await page.evaluate(()=>Monaco.editor.getEditors()[0].getSelections().length),2);
    await invoke(await openMenu('Shift+F10'),'paste','한글');
    assert.equal(await text(),'한글 한글','Menu paste uses Monaco multi-cursor edits');
    await invoke(await openMenu('ContextMenu'),'undo');
    assert.equal(await text(),'item item');
    await invoke(await openMenu('Shift+F10'),'redo');
    assert.equal(await text(),'한글 한글');
    const stale = await openMenu('Shift+F10');
    await press('Control+End');
    await invoke(stale,'paste','old');
    assert.equal(await text(),'한글 한글','A delayed paste cannot follow a moved caret');
    const oldTab = await openMenu();
    await load('txt','read only',{readOnly:true},true);
    const locked = await openMenu();
    assert.equal(locked.writable,false);
    await invoke(locked,'paste','blocked');
    await invoke(oldTab,'paste','other tab');
    assert.equal(await text(),'read only');
    await send({type:'dispose',id:active});
    await select(oldTab.id);
    await invoke(oldTab,'paste','late reply');
    assert.equal(await text(),'한글 한글','Switching back invalidates the original menu');

    // A native clipboard read can finish after focus moves without changing the selection.
    await load('txt','target text\nlast');
    const selectTarget = () => page.evaluate(() =>
      Monaco.editor.getEditors()[0].setSelection(new Monaco.Selection(1,1,1,7)));
    for (const [key,widget] of [['Control+f','.find-widget'],['F1','.quick-input-widget']]) {
      await selectTarget();
      const pending = await openMenu('Shift+F10');
      await press(key);
      await page.waitForFunction(selector=>document.activeElement.closest(selector),widget);
      await invoke(pending,'paste','late');
      assert.equal(await text(),'target text\nlast',key+' keeps the selected code intact');
      assert.ok(await page.evaluate(selector=>!!document.activeElement.closest(selector),widget));
      await press('Escape');
      await page.waitForFunction(()=>Monaco.editor.getEditors()[0].hasTextFocus());
    }
    await selectTarget();
    const leftEditor = await openMenu('Shift+F10');
    await page.locator('#encoding').focus();
    await page.evaluate(()=>Monaco.editor.getEditors()[0].focus());
    await invoke(leftEditor,'paste','late');
    assert.equal(await text(),'target text\nlast','Refocusing the editor cannot revive a paste');

    // Keep the palette close and the first editor key in a single task, before
    // Monaco's deferred blur notification. Waiting a frame hides this race.
    await press('F1');
    await page.waitForFunction(()=>document.activeElement.closest('.quick-input-widget'));
    assert.deepEqual(await page.evaluate(()=>{
      const v=Monaco.editor.getEditors()[0];
      const end=()=>document.activeElement.dispatchEvent(new KeyboardEvent('keydown',
        {key:'End',code:'End',keyCode:35,ctrlKey:true,bubbles:true,cancelable:true}));
      end();
      const inPalette=v.getSelection().toString();
      v.trigger('test','quickInput.hide');
      v.focus();
      end();
      return [inPalette,v.getSelection().toString()];
    }),['[1,1 -> 1,7]','[2,5 -> 2,5]']);
    await page.keyboard.type('!');
    assert.equal(await text(),'target text\nlast!','The first keystroke cannot overwrite the restored selection');

    // Both transports use Monaco's paste handler. The shared view must be
    // released exactly once, including cancelled and replayed requests.
    // Build UTF-16 payloads just like the native sender. A split may carry
    // an empty draft or one whose first character is an actual BOM.
    const sharedText = (header,text,draft=null) => page.evaluate(({header,text,draft})=>{
      const raw = text + (draft ?? '');
      const bytes = new Uint16Array(raw.length);
      for (let i=0; i<raw.length; i++) bytes[i]=raw.charCodeAt(i);
      window.released=[];
      receiveBuffer({additionalData:{header,draftOffset:draft == null ? -1 : text.length},getBuffer:()=>bytes.buffer});
      return released.length===1 && released[0]===bytes.buffer;
    },{header,text,draft});
    const pasteBuffer = ({id,request},value) => sharedText({id,request,type:'contextMenuResult',action:'paste'},value);
    await load('txt','');
    const payload = '\uFEFF한글🙂<tag>\r\n'.repeat(1024);
    const shared = await openMenu('Shift+F10');
    assert.ok(await pasteBuffer(shared,payload));
    assert.equal(await text(),payload.replaceAll('\r\n','\n'));
    assert.ok(await pasteBuffer(shared,'replayed'));
    await press('Control+z');
    assert.equal(await text(),'','A single undo removes the entire paste');
    const staleBuffer = await openMenu('Shift+F10');
    await press('Control+f');
    await page.waitForFunction(()=>document.activeElement.closest('.find-widget'));
    assert.ok(await pasteBuffer(staleBuffer,payload));
    assert.equal(await text(),'','Late shared data cannot edit the background model');
    await press('Escape');

    const loadHeader = {type:'load',id:active,name:'source.txt',lang:'ko-KR',labels:{line:'행',column:'열'},
      limit:8*1024*1024-1,format:'UTF-8',focus:true,transfer:{crlf:false}};
    const base = '가🙂<tag>\n'.repeat(10240);
    for (const draft of ['', '\uFEFFdraft 한글🙂\n'+base]) {
      assert.ok(await sharedText({...loadHeader,load:42},base,draft));
      assert.equal(await text(),draft);
      assert.equal(await page.evaluate(id=>remoteEditor.loaded(id),active),42);
      assert.equal(await dirty(),true);
      await press('Control+z');
      assert.equal(await text(),base);
      assert.equal(await dirty(),false);
    }
    const compared = '다른 파일\n'+base;
    assert.ok(await sharedText({type:'comparison',id:active,other:{format:'UTF-8',crlf:false}},compared));
    assert.ok(await page.evaluate(s=>Monaco.editor.getModels().some(m=>m.getValue()===s),compared));
    await page.locator('#close-diff').click();
    assert.equal(await text(),base);

    // A restored selection must not synchronously scan every line twice.
    const metric = await page.evaluate(()=>{
      const editor=Monaco.editor.getEditors()[0],model=editor.getModel();
      const measure=model.getCharacterCountInRange.bind(model);
      let calls=0;
      model.getCharacterCountInRange=r=>{calls++;return measure(r)};
      for(let i=1;i<=8;i++)editor.setSelection(new Monaco.Selection(1,1,model.getLineCount()-i,1));
      editor.setSelection(model.getFullModelRange());
      return calls;
    });
    assert.equal(metric,0);
    await page.waitForFunction(n=>document.querySelector('#cursor').textContent.includes(n.toLocaleString()+'자 선택'),[...base].length);
    await press('Control+End');
    await page.waitForFunction(()=>!document.querySelector('#cursor').textContent.includes('자 선택'));

    await press('F1');
    await page.waitForFunction(()=>document.activeElement.closest('.quick-input-widget'));
    await send({type:'dispose',id:active});
    await page.locator('.quick-input-widget').waitFor({state:'hidden'});

    const wrapped = () => page.evaluate(()=>Monaco.editor.getEditors()[0].getLayoutInfo().isViewportWrapping);
    const lineHeight = () => page.evaluate(()=>{
      const v=Monaco.editor.getEditors()[0];
      return v.getTopForLineNumber(2)-v.getTopForLineNumber(1);
    });
    const body = '센서 serialOtherDevice ' + 'abc123 '.repeat(48) + '\n끝';
    await load('txt',body,{crlf:true});
    const wrappedId = active;
    assert.equal(await wrapped(),false);
    const oneRow = await lineHeight();
    await page.evaluate(()=>Monaco.editor.getEditors()[0].setSelection(new Monaco.Selection(1,4,1,21)));
    await press('Alt+z');
    const wide = await lineHeight();
    assert.ok(await wrapped() && wide > oneRow,'Wrap to the viewport, without inserting a newline');
    assert.deepEqual(await page.evaluate(()=>remoteEditor.lines()),[1,2]);
    assert.equal(await page.evaluate(()=>Monaco.editor.getEditors()[0].getSelection().toString()),'[1,4 -> 1,21]');
    assert.equal(await dirty(),false);
    assert.equal(await eol(),'\r\n');
    const firstWidth = await page.evaluate(()=>Monaco.editor.getEditors()[0].getLayoutInfo().width);
    await page.setViewportSize({width:420,height:500});
    await page.waitForFunction(width=>Monaco.editor.getEditors()[0].getLayoutInfo().width<width,firstWidth);
    assert.ok(await lineHeight()>wide,'Wrap again on a narrower pane');
    const narrow = await lineHeight();
    await page.locator('#larger').click();
    assert.ok(await lineHeight()>narrow,'Reflow on zoom');
    await page.locator('#font-size').click();
    await page.setViewportSize({width:880,height:500});
    await page.waitForFunction(width=>Monaco.editor.getEditors()[0].getLayoutInfo().width===width,firstWidth);
    const menuBeforeSwitch = await openMenu('Shift+F10');
    assert.equal(menuBeforeSwitch.wordWrap,true);
    await load('txt',body,{readOnly:true},true);
    assert.equal(await wrapped(),false);
    const readMenu = await openMenu();
    assert.equal(readMenu.wordWrap,false);
    await invoke(readMenu,'wordWrap');
    assert.ok(await wrapped(),'Read-only menu can wrap');
    await press('Alt+z');
    assert.equal(await wrapped(),false);
    assert.equal(await text(),body);
    assert.equal(await dirty(),false);
    await press('F1');
    await page.locator('.quick-input-widget input').waitFor();
    const readCommands = await page.evaluate(()=>Monaco.editor.getEditors()[0].getSupportedActions().map(a=>a.id));
    for (const action of ['sortLinesAscending','removeBrackets','startFindReplaceAction','triggerSuggest'])
      assert.equal(readCommands.some(id=>id.endsWith('editor.action.'+action)),false,action);
    await press('Escape');
    await page.locator('.quick-input-widget').waitFor({state:'hidden'});
    // Monaco clears the quick pick's navigation context in a deferred blur
    // callback. Let it complete before transferring focus to another model.
    await page.evaluate(()=>new Promise(resolve=>setTimeout(resolve,0)));
    await send({type:'dispose',id:active});
    await select(wrappedId);
    await invoke(menuBeforeSwitch,'wordWrap');
    assert.ok(await wrapped(),'An old menu cannot change the restored tab');
    assert.deepEqual(await takeSnapshot(),{text:body,crlf:true});
    await finish(false);
    const parked = await page.evaluate(id=>remoteEditor.transferPristine(id),active);
    assert.ok(parked,'A display change does not create undo history');
    await load('txt',body,{crlf:true,transfer:parked});
    assert.ok(await wrapped());
    await press('Control+End');
    await page.keyboard.type('!');
    const splitView = await page.evaluate(id=>remoteEditor.transfer(id),active);
    await load('txt',body,{crlf:true,transfer:splitView});
    assert.ok(await wrapped());
    assert.equal(await text(),body+'!');
    await press('Control+z');
    assert.equal(await dirty(),false);

    const longLine = 'ab '.repeat(2000);
    await load('txt',longLine);
    await press('End');
    const caretVisible = () => page.waitForFunction(()=>{
      const v=Monaco.editor.getEditors()[0], p=v.getScrolledVisiblePosition(v.getPosition());
      const {width,height}=v.getLayoutInfo();
      return p && p.top>=0 && p.top<height && p.left>=0 && p.left<width;
    });
    await caretVisible();
    await press('Alt+z');
    await caretVisible();
    assert.deepEqual(await page.evaluate(()=>remoteEditor.lines()),[1,1]);
    await send({type:'load',id:active,text:body,readOnly:true,limit:1024,name:'page.log',
      lang:'ko-KR',labels:{line:'행',column:'열'},format:'UTF-8',focus:true});
    assert.ok(await wrapped(),'A reload or read-only page change keeps the tab setting');
    await press('Alt+z');
    await load('txt',body);
    const palette = page.locator('.quick-input-widget');
    const runCommand = async label => {
      await palette.locator('input').waitFor();
      await page.keyboard.insertText(label);
      await palette.locator('.monaco-list-row.focused').filter({hasText:label}).waitFor();
      await press('Enter');
      await palette.waitFor({state:'hidden'});
    };
    await press('F1');
    await runCommand('자동 줄 바꿈');
    assert.equal(await wrapped(),true);
    await press('F1');
    await runCommand('편집기 상황에 맞는 메뉴 표시');
    assert.equal(await page.evaluate(()=>sent.at(-1).type),'contextMenuRequested');
    await press('F1');
    await runCommand('공백 문자 표시 전환');
    assert.equal(await page.evaluate(()=>Monaco.editor.getEditors()[0].getRawOptions().renderWhitespace),'all');
    await invoke(await openMenu('Shift+F10'),'commands');
    await runCommand('미니맵 표시 전환');
    assert.equal(await page.evaluate(()=>Monaco.editor.getEditors()[0].getRawOptions().minimap.enabled),true);
    assert.equal(await dirty(),false);
    await press('Control+Shift+p');
    await palette.locator('input').waitFor();
    const previousModel = active;
    await load('txt','serialLocalDevice\nserial',{},true);
    await palette.waitFor({state:'hidden'});
    assert.equal(await page.evaluate(()=>Monaco.editor.getEditors()[0].getRawOptions().minimap.enabled),false);
    await press('Control+End');
    await press('Control+Space');
    const suggestions = page.locator('.suggest-widget.visible');
    await suggestions.getByText('serialLocalDevice').waitFor();
    assert.equal(await suggestions.getByText('serialOtherDevice').count(),0,'Only suggest from this document');
    await press('Enter');
    assert.equal(await text(),'serialLocalDevice\nserialLocalDevice');
    await press('Control+z');
    assert.equal(await dirty(),false);
    await send({type:'dispose',id:previousModel});
    await load('txt','zebra\napple');
    await press('F1');
    await palette.locator('input').waitFor();
    await page.keyboard.insertText('바꾸기');
    // The substring also matches "Transpose Characters" in Korean.
    await palette.locator('.monaco-list-row .label-name').filter({hasText:/^바꾸기$/}).click();
    await page.locator('.find-widget .replace-part').waitFor();
    await press('Escape');
    await press('Control+Shift+p');
    await runCommand('줄을 오름차순 정렬');
    assert.equal(await text(),'apple\nzebra');
    await press('Control+z');
    assert.equal(await dirty(),false);

    // Compare the server-side normalization fixtures against the bundled
    // Monaco buffer, including ties and classic Mac line endings.
    for (const [raw,crlf] of [
      ['a\r\nb\nc',false], ['a\r\nb\nc\r\n',true], ['a\nb\r\nc\n',false],
      ['a\rb\nc',false], ['a\rb\rc',true], ['a\r\nb\rc\n',true]
    ]) {
      const expected = await page.evaluate(raw=>{
        const model=Monaco.editor.createModel(raw,'plaintext');
        try { return model.getValue(); } finally { model.dispose(); }
      },raw);
      await load('txt',raw.replace(/\r\n?/g,'\n'),{crlf});
      assert.equal(await page.evaluate(()=>Monaco.editor.getEditors()[0].getModel().getValue()),expected);
      assert.equal(await picker.inputValue(),crlf?'CRLF':'LF');
      assert.equal(await dirty(),false);
    }
    await load('txt','a\nb\nc',{limit:6});
    await selectEol('CRLF');
    assert.equal(await eol(),'\r\n');
    assert.equal(await dirty(),true);
    await waitLimit(true);
    assert.equal(await snapshot(),false,'EOL conversion can exceed the upload limit');
    assert.equal(await picker.isDisabled(),true);
    await finish(false);
    await press('Control+z');
    await waitLimit(false);
    assert.equal(await picker.inputValue(),'LF');
    assert.equal(await dirty(),false);
    await press('Control+y');
    assert.equal(await picker.inputValue(),'CRLF');
    await selectEol('LF');
    assert.equal(await dirty(),false);
    await load('txt','가\n나\n',{codePage:949,limit:8});
    await selectEol('CRLF');
    const onlyEol = await page.evaluate(id=>remoteEditor.transfer(id),active);
    assert.equal(onlyEol.crlf,true);
    await load('txt','가\n나\n',{codePage:949,limit:8,transfer:onlyEol});
    assert.deepEqual(await takeSnapshot(),{text:'가\n나\n',crlf:true});
    await finish(true);
    assert.equal(await dirty(),false);
    await press('Control+z');
    assert.equal(await picker.inputValue(),'LF');
    assert.equal(await dirty(),true);
    await press('Control+y');
    assert.equal(await dirty(),false);
    await load('txt','a\nb',{bom:true,codePage:1201,limit:9});
    await selectEol('CRLF');
    assert.equal(await snapshot(),false,'Count both bytes of a UTF-16 CR');
    await finish(false);
    await load('txt','a\nb');
    await selectEol('CRLF');
    await press('Control+End');
    await page.keyboard.type('!');
    const both = await page.evaluate(id=>remoteEditor.transfer(id),active);
    await load('txt','a\nb',{transfer:both});
    assert.deepEqual(await takeSnapshot(),{text:'a\nb!',crlf:true});
    await finish(true);
    await press('Control+z');
    assert.equal(await text(),'a\nb');
    assert.equal(await eol(),'\r\n');
    await press('Control+z');
    assert.equal(await eol(),'\n');
    await press('Control+y');
    await press('Control+y');
    assert.equal(await text(),'a\nb!');
    assert.equal(await dirty(),false);
    // A redo range calculated on LF used to leave a tail of the CRLF source.
    await load('txt','ab\ncd\nef\n',{crlf:true});
    await selectEol('LF');
    await press('Control+a');
    await page.keyboard.type('z');
    const split = await page.evaluate(id=>remoteEditor.transfer(id),active);
    await load('txt','ab\ncd\nef\n',{crlf:true,transfer:split});
    assert.deepEqual(await takeSnapshot(),{text:'z',crlf:false});
    await finish(true);
    await press('Control+z');
    await press('Control+z');
    assert.equal(await text(),'ab\ncd\nef\n');
    assert.equal(await eol(),'\r\n');
    await press('Control+y');
    await press('Control+y');
    assert.equal(await text(),'z');
    assert.equal(await dirty(),false);
    await press('Control+End');
    await page.keyboard.type('!');
    assert.deepEqual(await takeSnapshot(),{text:'z!',crlf:false});
    await finish(true);
    await load('txt','a\nb',{readOnly:true,crlf:true});
    assert.equal(await picker.isDisabled(),true);
    assert.equal(await picker.inputValue(),'CRLF');
    assert.ok(await page.locator('#encoding').isDisabled());
    await load('txt','한글',{codePage:949,limit:6,format:'EUC-KR (CP949)'});
    await page.locator('#encoding').click();
    assert.deepEqual(await page.evaluate(()=>sent.at(-1)),{type:'encoding',id:active});
    await page.evaluate(()=>Monaco.editor.getEditors()[0].focus());
    await press('Control+End');
    await page.keyboard.type('!');
    assert.equal(await snapshot(),'한글!');
    await send({type:'finish',id:active,saved:true,encoding:{codePage:65001,bom:false,format:'UTF-8'}});
    assert.equal(await page.locator('#encoding').textContent(),'UTF-8');
    await page.keyboard.type('a');
    assert.equal(await snapshot(),false);
    await finish(false);
    assert.equal(await page.evaluate(()=>remoteEditor.snapshotForEncoding().text),'한글!a');
    await finish(false);
    await load('txt','a\nb\nc');
    await page.evaluate(()=>{
      const v=Monaco.editor.getEditors()[0];
      v.executeEdits('test',[{range:new Monaco.Range(1,1,1,1),text:'u'}]);
      v.pushUndoStop();
      v.executeEdits('test',[{range:new Monaco.Range(1,3,2,1),text:''}]);
      v.pushUndoStop();
      for(let i=0;i<140;i++){
        v.executeEdits('test',[{range:new Monaco.Range(1,1,1,1),text:'\n'}]);
        v.pushUndoStop();
      }
      for(let i=0;i<141;i++) v.trigger('keyboard','undo');
    });
    assert.deepEqual(await takeSnapshot(),{text:'ua\nb\nc',crlf:false});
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
    // Empty files and files without an EOL use the host-provided default.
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
    assert.equal(await eol(),'\r\n');
    assert.deepEqual(await takeSnapshot(),{text:'한글\nb',crlf:true});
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
    await load('txt','abc');
    await press('Control+End');
    await ime.send('Input.imeSetComposition',{text:'ㅎ',selectionStart:1,selectionEnd:1});
    await press('Control+s');
    const saves = () => page.evaluate(id=>sent.filter(m=>m.type==='save' && m.id===id).length,active);
    assert.equal(await saves(),0);
    await ime.send('Input.insertText',{text:'한'});
    await page.waitForFunction(id=>sent.some(m=>m.id===id && m.type==='save'),active);
    assert.equal(await saves(),1);
    assert.equal(await snapshot(),'abc한');
    await finish(true);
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
    // Normalizing a mixed file can put its unedited model over the limit.
    await load('txt','a\nb\nc\n',{crlf:true,limit:8});
    await page.keyboard.type('x');
    await waitLimit(true);
    await press('Control+z');
    await waitLimit(false);
    assert.equal(await dirty(),false);
    await load('txt','a'.repeat(300000));
    assert.equal(await page.evaluate(()=>{
      const v=Monaco.editor.getEditors()[0], m=v.getModel(), read=m.getValue;
      let reads=0;
      m.getValue=function(...a){ reads++; return read.apply(this,a); };
      try {
        for(let i=0; i<20; i++)
          v.executeEdits('test',[{range:new Monaco.Range(1,1,1,2),text:i%2?'a':'b'}]);
        return reads;
      } finally { m.getValue=read; }
    }),0,'Equal-length edits must not read the entire document synchronously');
    await page.waitForFunction(()=>!remoteEditor.dirty());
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
    assert.equal(await page.evaluate(()=>remoteEditor.snapshot().text.length),maxBytes-1);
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
    await load('txt',Array(1024).fill('a').join('\n'));
    await page.evaluate(()=>Monaco.editor.getEditors()[0].setSelections(
      Array.from({length:1024},(_,i)=>new Monaco.Selection(i+1,1,i+1,1))));
    const row = 'HELLO-1234567890123';
    await paste(Array(1023).fill(row).join('\n'));
    assert.equal(await page.evaluate(()=>sent.at(-1).type),'pasteLimit','Still bound replicated pastes');
    await paste(Array(1024).fill(row).join('\r\n')+'\r\n');
    assert.equal(await text(),Array(1024).fill(row+'a').join('\n'),'Spread by line even above the replication threshold');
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
    await press('Alt+z');
    assert.ok(await wrapped());
    assert.ok(await page.locator('.view-line').count()<300,'Long wrapped lines still use a virtual viewport');
    await press('Alt+z');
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
    await require('./test_sftp_tools.cjs')({page,load,press,text,dirty,send,select,openMenu,invoke,eol});
    assert.deepEqual(errors,[]);
    console.log('PASS Monaco wrap, palette, suggestions, offline languages, view state, search, save, undo, read-only, UTF-8 limits and Korean IME');
  } finally { await browser.close(); }
})().catch(err=>{console.error(err);process.exitCode=1;});

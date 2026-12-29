const assert = require('node:assert/strict');

module.exports = async function checkEditorTools({page,load,press,text,dirty,send,select,openMenu,eol}) {
  const chord = async letter => { await press('Control+k'); await press(letter); };
  const options = () => page.evaluate(()=>{
    const editor = Monaco.editor.getEditors()[0], model = editor.getModel();
    return {language:model.getLanguageId(), sticky:editor.getRawOptions().stickyScroll.enabled,
      guides:editor.getRawOptions().guides.bracketPairs, tabSize:model.getOptions().tabSize};
  });
  const pick = async query => {
    const box = page.locator('.quick-input-widget');
    await box.locator('input').waitFor();
    if (query) await page.keyboard.insertText(query);
    await box.locator('.monaco-list-row.focused').first().waitFor();
    await press('Enter');
  };
  // Keep the normal editor and its other Ctrl+K commands available.
  await load('txt','draft');
  assert.equal(await page.locator('#compare, #comparison').count(),0);
  assert.ok(await page.evaluate(()=>{
    const editor = Monaco.editor.getEditors()[0];
    return !editor.getAction('sftp.compare') && !editor.getAction('sftp.remoteCompare');
  }));
  await chord('d');
  assert.equal(await page.evaluate(()=>Monaco.editor.getDiffEditors().length),0);
  assert.equal(await text(),'draft');
  assert.equal(await dirty(),false);

  await load('txt','alpha\nbeta',{crlf:true});
  await press('Control+Home');
  await press('Shift+End');
  assert.match(await page.locator('#cursor').innerText(),/5자 선택/);
  assert.equal((await options()).sticky,false);
  await chord('m');
  await pick('json');
  await page.waitForFunction(()=>Monaco.editor.getEditors()[0].getModel().getLanguageId()==='json');
  assert.ok((await options()).guides && (await options()).sticky);
  assert.equal(await dirty(),false);
  assert.equal(await eol(),'\r\n');
  await page.locator('#indent').click();
  await pick('공백을 사용한 들여쓰기');
  await page.locator('.quick-input-widget .label-name').filter({hasText:/^2$/}).click();
  assert.equal((await options()).tabSize,2);
  assert.equal(await dirty(),false);
  await page.evaluate(()=>Monaco.editor.getEditors()[0].trigger('test','sftp.stickyScroll'));
  assert.equal((await options()).sticky,false);
  const first = (await openMenu()).id;
  await load('txt','another',{},true);
  const other = (await openMenu()).id;
  assert.equal((await options()).language,'plaintext');
  await select(first);
  await send({type:'dispose',id:other});
  const savedOptions = await options();
  assert.deepEqual(savedOptions,{language:'json',sticky:false,guides:true,tabSize:2});
  const transfer = await page.evaluate(id=>remoteEditor.transferPristine(id),first);
  await load('txt','alpha\nbeta',{crlf:true,transfer});
  assert.deepEqual(await options(),savedOptions);

  // JSON has local token colors and bracket pairs, without a language worker.
  await load('json','{"port":}');
  await page.waitForTimeout(550);
  assert.equal(await page.locator('#problems').count(),0);
  assert.equal(await page.evaluate(()=>Monaco.editor.getModelMarkers({}).length),0);
  assert.equal(await page.evaluate(()=>!!Monaco.editor.getEditors()[0].getAction('editor.action.formatDocument')),false);
  assert.ok(!page.workers().some(worker=>worker.url().includes('json-worker')));
  assert.equal(await text(),'{"port":}');
  assert.equal(await dirty(),false);
  for (const language of ['json','jsonc','jsonl']) {
    await load(language,'{"port":1}');
    await page.waitForFunction(()=>new Set([...document.querySelectorAll('.view-line span[class*=mtk]')]
      .map(el=>getComputedStyle(el).color)).size>1);
    assert.equal((await options()).language,language);
  }
  await load('json',' '.repeat(1024*1024)+'{}');
  assert.equal((await options()).sticky,false);
  await checkStickyRows(page,load,send,dirty);

  console.log('PASS Monaco single editor, language, indentation, sticky scroll and token-only JSON');
};

async function checkStickyRows(page,load,send,dirty) {
  const title = '장비 연결 설정 ' + 'long_heading_'.repeat(8);
  const body = ['{"' + title + '": {','  "통신 채널": [',
    ...Array.from({length:90},(_,i)=>'    {"id": '+i+', "message": "'+'ABC'.repeat(70)+'"},'),
    '    {}','  ]','}}'].join('\n');
  await load('json',body);
  for(const [width,height,size,light] of [[880,500,13,false],[400,300,10,true],[640,340,20,false],[320,280,32,true]]) {
    await page.setViewportSize({width,height});
    await send({type:'theme',light});
    await page.evaluate(size=>window.dispatchEvent(new StorageEvent('storage',
      {key:'sftp.fontSize',newValue:String(size)})),size);
    await page.waitForFunction(width=>Monaco.editor.getEditors()[0].getLayoutInfo().width===width,width);
    await page.evaluate(()=>{
      const editor=Monaco.editor.getEditors()[0];
      editor.setScrollTop(editor.getTopForLineNumber(45));
      editor.setScrollLeft(400);
    });
    await page.waitForFunction(size=>{
      const rows = [...document.querySelectorAll('#editor .sticky-line-content')];
      return rows.length && rows.every(el=>parseFloat(getComputedStyle(el).fontSize)===size);
    },size);
    const state=await page.evaluate(()=>{
      const v=Monaco.editor.getEditors()[0], info=v.getLayoutInfo();
      const rows=[...document.querySelectorAll('#editor .sticky-line-content')];
      const pinned=document.querySelector('#editor .sticky-widget').getBoundingClientRect();
      return {left:v.getScrollLeft(), count:rows.length, height:pinned.height, available:info.height,
        fits:rows.every(el=>{
          const rect=el.getBoundingClientRect();
          return rect.left>=info.contentLeft-1 && rect.right<=info.width && rect.top>=pinned.top-1 &&
            rect.bottom<=pinned.bottom+1 && rect.height>=parseFloat(getComputedStyle(el).lineHeight)-1;
        }), footer:document.querySelector('footer').scrollWidth<=innerWidth};
    });
    assert.ok(state.fits && state.footer && state.left>0 && state.count<=3 &&
      state.height<=state.available*.4,JSON.stringify({width,size,state}));
    const row=page.locator('#editor .sticky-line-content').first();
    await row.hover();
    assert.ok((await row.getAttribute('title'))?.includes('장비 연결 설정'));
    assert.equal(await dirty(),false);
  }
  await page.setViewportSize({width:880,height:500});
  await send({type:'theme',light:false});
  await page.locator('#font-size').click();
}

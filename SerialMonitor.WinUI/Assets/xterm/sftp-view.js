'use strict';

// Use the same locale as the bundled Monaco command palette.
const sftpUi = location.search === '?ko' ? {
  language:'언어 모드 변경', indent:'들여쓰기 변경', spaces:'공백', tabs:'탭', selected:'자 선택',
  sticky:'고정 스크롤 전환', brackets:'괄호 연결선 전환', defaultMode:'처음 열 때와 동일',
  saved:'마지막 저장본', current:'편집본', compare:'마지막 저장본과 비교', remote:'장비 파일과 비교',
  previous:'이전 변경', next:'다음 변경', restore:'이 변경 되돌리기', inline:'한 화면', side:'나란히',
  close:'비교 닫기', same:'텍스트 동일', incomplete:'비교 미완료', failed:'비교 실패',
  compareButton:'변경 비교', restoreHint:'편집본의 표시된 변경만 되돌립니다. 장비에는 저장하지 않습니다.',
  restoreLines:lines => lines + '행 되돌리기', restoreDeletion:'삭제한 줄 복원', change:'변경', retry:'비교를 닫고 다시 시도하세요.'
} : {
  language:'Change Language Mode', indent:'Change Indentation', spaces:'Spaces', tabs:'Tabs', selected:' selected',
  sticky:'Toggle Sticky Scroll', brackets:'Toggle Bracket Pair Guides', defaultMode:'As opened',
  saved:'Last saved', current:'Editor', compare:'Compare with Saved', remote:'Compare with Device File',
  previous:'Previous change', next:'Next change', restore:'Revert this change', inline:'Inline', side:'Side by side',
  close:'Close comparison', same:'Identical text', incomplete:'Comparison incomplete', failed:'Comparison failed',
  compareButton:'Compare changes', restoreHint:'Revert the highlighted change in the editor. The device file stays unchanged.',
  restoreLines:lines => 'Revert line ' + lines, restoreDeletion:'Restore deleted lines', change:'Change', retry:'Close the comparison and try again.'
};

class SftpView {
  constructor(editor, current, remote) {
    this.editor = editor;
    this.current = current;
    this.compare = new SftpComparison(editor,sftpUi);
    this.language = document.querySelector('#language');
    this.indent = document.querySelector('#indent');
    const compare = document.querySelector('#compare');
    compare.textContent = sftpUi.compareButton;
    compare.title = sftpUi.compare + ' (Ctrl+K D)';
    compare.setAttribute('aria-label',compare.title);
    compare.onclick = () => this.showComparison();
    this.language.onclick = () => this.selectLanguage();
    this.indent.onclick = () => this.selectIndent();
    const chord = letter => [Monaco.KeyMod.chord(Monaco.KeyMod.CtrlCmd | Monaco.KeyCode.KeyK,letter)];
    editor.addAction({id:'sftp.language', label:sftpUi.language, keybindings:chord(Monaco.KeyCode.KeyM),
      run:() => this.selectLanguage()});
    editor.addAction({id:'sftp.indent', label:sftpUi.indent, run:() => this.selectIndent()});
    editor.addAction({id:'sftp.compare', label:sftpUi.compare, precondition:'!editorReadonly',
      keybindings:chord(Monaco.KeyCode.KeyD),run:() => this.showComparison()});
    this.online = editor.createContextKey('sftpOnline',false);
    editor.addAction({id:'sftp.remoteCompare', label:sftpUi.remote, precondition:'!editorReadonly && sftpOnline',run:remote});
    editor.onDidChangeModelOptions(() => this.update());
    this.setupStickyLines();
    // Token colors, matching brackets and typing pairs only. No JSON service.
    for (const id of ['json','jsonc']) {
      Monaco.languages.setLanguageConfiguration(id,{
        brackets:[['{','}'],['[',']']],
        autoClosingPairs:[['{','}'],['[',']'],['"','"']].map(([open,close]) => ({open,close,notIn:['string']})),
        comments:id === 'jsonc' ? {lineComment:'//',blockComment:['/*','*/']} : undefined
      });
    }
  }

  setupStickyLines() {
    // Monaco sizes sticky rows to the horizontal scroll range. With fixed
    // headings the usable width ends at the minimap or the scrollbar.
    // The inner editor DOM is absent during warmup and replaced on tab changes.
    const editor = this.editor, root = editor.getContainerDomNode();
    const resize = info => {
      root.style.setProperty('--sftp-heading-width',Math.max(0,info.contentWidth - info.verticalScrollbarWidth) + 'px');
      root.style.setProperty('--sftp-scrollbar',info.verticalScrollbarWidth + 'px');
    };
    editor.onDidLayoutChange(resize);
    resize(editor.getLayoutInfo());
    const preview = event => {
      const row = event.target.closest('.sticky-line-content');
      const model = editor.getModel();
      if (!row || !model || row.contains(event.relatedTarget)) return;
      const number = Number(row.className.match(/\bstickyLine(\d+)\b/)?.[1]);
      if (!(number >= 1 && number <= model.getLineCount())) return;
      const end = model.getLineMaxColumn(number);
      row.title = model.getValueInRange(new Monaco.Range(number,1,number,Math.min(end,513))).trim() +
        (end > 513 ? '…' : '');
    };
    root.addEventListener('mouseover',preview);
    root.addEventListener('focusin',preview);
  }

  showComparison(other) {
    const doc = this.current();
    if (!doc || doc.composing || doc.blocked) return;
    this.compare.open(doc,other);
  }

  update() {
    const doc = this.current();
    if (!doc || this.editor.getModel() !== doc.model) return;
    this.online.set(doc.online);
    const {tabSize,insertSpaces} = doc.model.getOptions();
    this.indent.textContent = (insertSpaces ? sftpUi.spaces : sftpUi.tabs) + ' ' + tabSize;
    this.indent.title = sftpUi.indent;
    this.language.textContent = doc.language;
    this.language.title = sftpUi.language + ' (Ctrl+K M) · ' + doc.language;
    document.querySelector('#compare').hidden = doc.blocked;
  }

  async pick(items, placeHolder) {
    const doc = this.current();
    if (!doc || doc.moving || doc.composing || doc.locked) return;
    this.editor.focus();
    const result = await Monaco.pick(items,{placeHolder,matchOnDescription:true});
    if (doc === this.current() && !doc.moving && !doc.locked && !doc.composing) return result;
  }

  async selectLanguage() {
    const doc = this.current();
    if (!doc) return;
    const items = Monaco.languages.getLanguages().map(({id,aliases,extensions}) =>
      ({id,label:aliases?.[0] || id, description:[id,...(extensions || []).slice(0,4)].join('  ')}));
    items.sort((a,b) => a.label.localeCompare(b.label));
    items.unshift({id:null,label:sftpUi.defaultMode,description:doc.defaultLanguage});
    const choice = await this.pick(items,sftpUi.language);
    if (!choice) return;
    doc.setLanguage(choice.id);
    this.editor.updateOptions(doc.displayOptions);
    this.update();
  }

  async selectIndent() {
    const items = ['indentUsingSpaces','indentUsingTabs','changeTabDisplaySize','detectIndentation',
      'indentationToSpaces','indentationToTabs'].map(name => this.editor.getAction('editor.action.' + name))
      .filter(action => action.isSupported()).map(action => ({label:action.label,action}));
    const choice = await this.pick(items,sftpUi.indent);
    if (!choice) return;
    this.editor.focus();
    await choice.action.run();
  }
}

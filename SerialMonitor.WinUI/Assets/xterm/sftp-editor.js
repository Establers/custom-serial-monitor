'use strict';

const remoteEditor = (() => {
  const host = window.chrome.webview;
  const {editor: api} = Monaco;
  const cursor = document.querySelector('#cursor');
  const eol = document.querySelector('#eol');
  const smaller = document.querySelector('#smaller');
  const larger = document.querySelector('#larger');
  const sizeButton = document.querySelector('#font-size');
  const sizeKey = 'sftp.fontSize';
  const defaultSize = 13;
  const documents = new Map();
  const post = (type, id, fields = {}) => host.postMessage({ type, id, ...fields });
  const matches = (action, event) => serialMonitorShortcuts.matches(action, event);
  window.MonacoEnvironment = { getWorker: () => new Worker('monaco-worker.js') };
  let editor, active, theme = 'vs-dark';

  function position() {
    const p = editor.getPosition();
    if (!active || !p) return;
    const {line,column} = active.labels;
    cursor.textContent = line + ' ' + p.lineNumber + '  ·  ' + column + ' ' + p.column;
  }

  function fontSize(value) {
    const size = Number(value);
    return Number.isInteger(size) && size >= 10 && size <= 32 ? size : defaultSize;
  }

  function resize(size) {
    size = Math.max(10, Math.min(32, size));
    editor.updateOptions({fontSize:size, lineHeight:Math.round(size * 1.5)});
    sizeButton.textContent = size + 'px';
    smaller.disabled = size === 10;
    larger.disabled = size === 32;
  }

  function zoom(delta) {
    resize(delta ? editor.getRawOptions().fontSize + delta : defaultSize);
    try { localStorage.setItem(sizeKey, editor.getRawOptions().fontSize); } catch { /* Storage is optional. */ }
  }

  function create() {
    let size = defaultSize;
    try { size = fontSize(localStorage.getItem(sizeKey)); } catch { /* Use the default. */ }
    editor = api.create(document.querySelector('main'), {
      model:null, readOnly:true, theme, editContext:false, automaticLayout:true,
      fontFamily:'"JetBrains Mono", Consolas, "Malgun Gothic", monospace', fontSize:size, lineHeight:Math.round(size * 1.5),
      fontLigatures:false, padding:{top:9,bottom:9}, minimap:{enabled:false}, stickyScroll:{enabled:false},
      scrollBeyondLastLine:false, maxTokenizationLineLength:2000, folding:true,
      bracketPairColorization:{enabled:true}, renderLineHighlight:'all',
      links:false, dragAndDrop:false, dropIntoEditor:{enabled:false}, pasteAs:{enabled:false},
      quickSuggestions:false, wordBasedSuggestions:'off', suggestOnTriggerCharacters:false,
      unusualLineTerminators:'off', trimAutoWhitespace:false, formatOnPaste:false, formatOnType:false,
      unicodeHighlight:{nonBasicASCII:false}, find:{addExtraSpaceOnTop:false}
    });
    resize(size);
    window.addEventListener('storage', ({key,newValue}) => {
      if (key === sizeKey) resize(fontSize(newValue));
    });
    for (const [button, delta] of [[smaller,-1],[sizeButton,0],[larger,1]]) {
      button.addEventListener('click', () => { zoom(delta); editor.focus(); });
    }
    document.querySelector('main').addEventListener('wheel', event => {
      if (!event.deltaY || !serialMonitorShortcuts.controlOnly(event)) return;
      event.preventDefault();
      event.stopPropagation();
      zoom(-Math.sign(event.deltaY));
    }, {capture:true, passive:false});
    eol.addEventListener('change', () => {
      if (!active || active.blocked || active.composing) return updateEol();
      const model = active.model;
      model.pushStackElement();
      model.pushEOL(eol.value === 'CRLF' ? api.EndOfLineSequence.CRLF : api.EndOfLineSequence.LF);
      model.pushStackElement();
      editor.focus();
    });
    editor.onDidChangeModelContent(event => {
      if (event.isEolChange || event.isUndoing || event.isRedoing) updateEol();
    });
    editor.onDidChangeCursorPosition(position);
    editor.onDidCompositionStart(() => { if (active) active.composing = true; });
    editor.onDidCompositionEnd(() => { if (active) active.composing = false; });
  }

  function updateEol() {
    if (!active) return;
    eol.value = active.crlf ? 'CRLF' : 'LF';
    eol.disabled = active.blocked;
  }

  function show(doc, focus) {
    if (active && active !== doc) {
      active.viewState = editor.saveViewState();
      active.composing = false;
      editor.trigger('sftp','closeFindWidget');
    }
    active = doc;
    const options = {readOnly:doc.blocked, ariaLabel:doc.name};
    if (editor.getModel() !== doc.model) {
      editor.updateOptions(options);
      editor.setModel(doc.model);
    }
    document.documentElement.lang = doc.lang;
    cursor.title = doc.labels.goToLine || 'Go to line (Ctrl+G)';
    smaller.title = doc.labels.smaller || 'Decrease font size';
    larger.title = doc.labels.larger || 'Increase font size';
    sizeButton.title = doc.labels.resetSize || 'Reset font size (13px)';
    const format = document.querySelector('#format');
    format.title = format.textContent = doc.language + '   ·   ' + doc.format;
    eol.title = doc.labels.eol || 'Select end of line sequence';
    eol.setAttribute('aria-label', eol.title);
    updateEol();
    editor.layout();
    if (doc.viewState) editor.restoreViewState(doc.viewState);
    doc.viewState = null;
    position();
    if (focus) editor.focus();
    post('loaded',doc.id);
  }

  function dispose(doc) {
    if (!doc) return;
    if (doc === active) {
      active = null;
      editor.setModel(null);
    }
    documents.delete(doc.id);
    doc.model.dispose();
  }

  // Bound the worst-case clipboard expansion across cursors before it
  // enters Monaco's undo stack. Normal edits can cross the save limit.
  document.addEventListener('paste', event => {
    if (!active || active.blocked || !editor.hasTextFocus() || !event.clipboardData || !event.cancelable) return;
    const text = event.clipboardData.getData('text/plain');
    if (text.length * editor.getSelections().length <= 16 * 1024 * 1024) return;
    event.preventDefault();
    event.stopImmediatePropagation();
    active.limited = null; // Refresh the notice on the next edit.
    active.notify('pasteLimit');
  },true);

  const find = () => editor.trigger('sftp','actions.find');
  const jump = () => { if (active && !active.locked) post('goToLine',active.id); };
  cursor.addEventListener('click',jump);
  document.addEventListener('keydown', event => {
    if (!active) return;
    const tab = ['NextTab','PreviousTab','NewSerialTab','ReopenSerialTab'].find(name => matches(name,event));
    const save = matches('SftpSave',event), go = matches('GoTo',event);
    const previous = matches('SearchPrevious',event), next = matches('SearchNext',event);
    if (!tab && !save && !go && !previous && !next && !matches('SearchFocus',event)) return;
    event.preventDefault();
    event.stopPropagation();
    if (event.repeat && !previous && !next) return;
    if (tab) post('shortcut',active.id,{action:tab});
    else if (save) { if (active.dirty && !active.blocked && !active.composing) post('save',active.id); }
    else if (go) jump();
    else if (previous || next) editor.trigger('sftp', previous ? 'editor.action.previousMatchFindAction' : 'editor.action.nextMatchFindAction');
    else find();
  },true);

  host.addEventListener('message', ({data}) => {
    const {type,id} = data;
    const doc = documents.get(id);
    if (type === 'theme') {
      const next = data.light ? 'vs' : 'vs-dark';
      if (theme === next) return;
      theme = next;
      document.documentElement.classList.toggle('light',data.light);
      if (editor) api.setTheme(theme);
    } else if (type === 'dispose') dispose(doc);
    else if (type === 'load' || type === 'show') {
      try {
        if (type === 'load') {
          dispose(doc);
          documents.set(id,new SftpDocument(data,post));
        }
        if (data.show === false) post('loaded',id);
        else show(documents.get(id),data.focus);
      } catch { post('failed',id); }
    } else if (type === 'resume' && doc?.moving) {
      doc.moving = false;
      if (active === doc) setReadOnly(doc);
    } else if (type === 'finish' && doc) {
      doc.finish(data.saved);
      if (active === doc) setReadOnly(doc);
    } else if (active && (id == null || active.id === id)) {
      if (type === 'focus') editor.focus();
      else if (type === 'find') find();
      else if (type === 'goToLine' && !active.locked && Number.isInteger(data.line) &&
               data.line >= 1 && data.line <= active.model.getLineCount()) {
        editor.setPosition({lineNumber:data.line,column:1});
        editor.revealLineInCenterIfOutsideViewport(data.line);
        editor.focus();
      }
    }
  });
  function setReadOnly(doc) {
    editor.updateOptions({readOnly:doc.blocked});
    updateEol();
  }

  function lock(id) {
    const doc = documents.get(id);
    if (!doc || doc.readOnly || doc.composing) return null;
    doc.locked = true;
    if (doc === active) setReadOnly(doc);
    return doc;
  }
  // Monaco caches character widths on creation. Resolve the local font
  // first so the caret and hit testing use the same face as the text.
  async function start() {
    try { await document.fonts.load('13px "JetBrains Mono"'); } catch { /* Use the fallback stack. */ }
    create();
    post('ready');
  }
  start();
  return {
    lines(id = active?.id) {
      return active?.id === id ? [editor.getPosition().lineNumber,active.model.getLineCount()] : null;
    },
    snapshot(id = active?.id) {
      const doc = lock(id);
      if (!doc) return null;
      if (doc.checkSize(true)) return false;
      return {text:doc.text, crlf:doc.crlf};
    },
    lockForReload(id) {
      return lock(id)?.dirty ?? null;
    },
    dirty(id = active?.id) {
      const doc = documents.get(id);
      return !doc || doc.dirty || doc.composing;
    },
    transferPristine(id) {
      const doc = documents.get(id);
      if (!doc || doc.dirty || doc.locked || doc.composing ||
          doc.model.canUndo() || doc.model.canRedo()) return null;
      doc.moving = true;
      if (active === doc) setReadOnly(doc);
      return {viewState:active === doc ? editor.saveViewState() : doc.viewState};
    },
    transfer(id) {
      const doc = documents.get(id);
      if (!doc || doc.composing || doc.locked) return null;
      return {viewState:doc === active ? editor.saveViewState() : doc.viewState,
        draft:doc.dirty ? doc.text : null, crlf:doc.crlf};
    }
  };
})();

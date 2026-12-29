'use strict';

const remoteEditor = (() => {
  const host = window.chrome.webview;
  const {editor: api} = Monaco;
  const cursor = document.querySelector('#cursor');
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

  function create() {
    editor = api.create(document.querySelector('main'), {
      model:null, readOnly:true, theme, editContext:false, automaticLayout:true,
      fontFamily:'"JetBrains Mono", Consolas, "Malgun Gothic", monospace', fontSize:13, lineHeight:20,
      fontLigatures:false, padding:{top:9,bottom:9}, minimap:{enabled:false}, stickyScroll:{enabled:false},
      scrollBeyondLastLine:false, maxTokenizationLineLength:2000, folding:true,
      bracketPairColorization:{enabled:true}, renderLineHighlight:'all',
      links:false, dragAndDrop:false, dropIntoEditor:{enabled:false}, pasteAs:{enabled:false},
      quickSuggestions:false, wordBasedSuggestions:'off', suggestOnTriggerCharacters:false,
      unusualLineTerminators:'off', trimAutoWhitespace:false, formatOnPaste:false, formatOnType:false,
      unicodeHighlight:{nonBasicASCII:false}, find:{addExtraSpaceOnTop:false}
    });
    editor.onDidChangeCursorPosition(position);
    editor.onDidCompositionStart(() => {
      if (!active) return;
      editor.pushUndoStop();
      active.composing = true;
    });
    editor.onDidCompositionEnd(() => {
      if (!active?.composing) return;
      active.composing = false;
      active.checkSize();
    });
  }

  function show(doc, focus) {
    if (active && active !== doc) {
      active.viewState = editor.saveViewState();
      if (active.composing) {
        active.composing = false;
        active.checkSize();
      }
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
    document.querySelector('#format').textContent = doc.format;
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

  document.addEventListener('paste', event => {
    if (!active || !editor.hasTextFocus() || !event.clipboardData || !event.cancelable) return;
    const text = event.clipboardData.getData('text/plain');
    if (text && !active.acceptsInsertion(text,editor.getSelections(),true)) {
      event.preventDefault();
      event.stopImmediatePropagation();
    }
  },true);

  // Check even a single key before it can replace redo history. Leave normal
  // typing to Monaco and keep multi-character commits atomic.
  document.addEventListener('beforeinput', event => {
    if (!active || active.composing || event.isComposing || !event.cancelable ||
        event.inputType !== 'insertText' || !event.data ||
        !editor.hasTextFocus()) return;
    const selections = editor.getSelections();
    if (!active.acceptsInsertion(event.data,selections)) {
      event.preventDefault();
      return;
    }
    if (event.data.length === 1) return;
    event.preventDefault();
    editor.pushUndoStop();
    editor.executeEdits('sftp',selections.map(range =>
      ({range,text:event.data,forceMoveMarkers:true})));
    editor.pushUndoStop();
  },true);
  const find = () => editor.trigger('sftp','actions.find');
  const jump = () => { if (active && !active.locked) post('goToLine',active.id); };
  cursor.addEventListener('click',jump);
  document.addEventListener('keydown', event => {
    if (!active) return;
    if (active.redoRejected && matches('DocumentRedo',event) && editor.hasTextFocus()) {
      event.preventDefault();
      event.stopPropagation();
      return;
    }
    const tab = ['NextTab','PreviousTab','NewSerialTab','ReopenSerialTab'].find(name => matches(name,event));
    const save = matches('SftpSave',event), go = matches('GoTo',event);
    const previous = matches('SearchPrevious',event), next = matches('SearchNext',event);
    if (!tab && !save && !go && !previous && !next && !matches('SearchFocus',event)) return;
    event.preventDefault();
    event.stopPropagation();
    if (event.repeat && !previous && !next) return;
    if (tab) post('shortcut',active.id,{action:tab});
    else if (save) { if (active.dirty && !active.blocked) post('save',active.id); }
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
      if (active === doc) editor.updateOptions({readOnly:doc.blocked});
    } else if (type === 'finish' && doc) {
      doc.finish(data.saved);
      if (active === doc) editor.updateOptions({readOnly:doc.blocked});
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
  // Start with no model: a speculative warm-up must never create or read a file.
  create();
  post('ready');
  return {
    lines(id = active?.id) {
      return active?.id === id ? [editor.getPosition().lineNumber,active.model.getLineCount()] : null;
    },
    snapshot(id = active?.id) {
      const doc = documents.get(id);
      if (!doc || doc.readOnly || doc.composing || doc.reverting) return null;
      doc.locked = true;
      if (doc === active) editor.updateOptions({readOnly:true});
      return doc.model.getValue();
    },
    dirty(id = active?.id) {
      const doc = documents.get(id);
      return !doc || doc.dirty || doc.composing;
    },
    transferPristine(id) {
      const doc = documents.get(id);
      if (!doc || doc.dirty || doc.locked || doc.composing || doc.reverting ||
          doc.model.canUndo() || doc.model.canRedo()) return null;
      doc.moving = true;
      if (active === doc) editor.updateOptions({readOnly:true});
      return {viewState:active === doc ? editor.saveViewState() : doc.viewState};
    },
    transfer(id) {
      const doc = documents.get(id);
      if (!doc || doc.composing || doc.reverting || doc.locked) return null;
      return {viewState:doc === active ? editor.saveViewState() : doc.viewState,
        draft:doc.dirty ? doc.model.getValue() : null};
    }
  };
})();

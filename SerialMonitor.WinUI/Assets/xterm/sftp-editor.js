'use strict';

const remoteEditor = (() => {
  const host = window.chrome.webview;
  const {editor: api, Range} = Monaco;
  const cursor = document.querySelector('#cursor');
  const utf8 = new TextEncoder();
  let editor, id, original, labels, dirty, edited, locked, parked, readOnly, limited, composing;
  let theme = 'vs-dark';
  const post = (type, fields = {}) => host.postMessage({ type, id, ...fields });
  const matches = (action, event) => serialMonitorShortcuts.matches(action, event);
  window.MonacoEnvironment = { getWorker: () => new Worker('monaco-worker.js') };

  function position() {
    const p = editor.getPosition();
    if (p) cursor.textContent = labels.line + ' ' + p.lineNumber + '  ·  ' + labels.column + ' ' + p.column;
  }
  function showLimit(value) {
    if (limited !== value) post('limit', { value: limited = value });
  }
  function changed(model, value) {
    const now = model.getValueLength() !== original.length || (value ?? model.getValue()) !== original;
    if (dirty !== now) post('dirty', { value: dirty = now });
  }

  // SFTP's size limit is on disk, including BOM and the original line endings.
  // Let Monaco handle IME and undo. Only check the final composed text.
  let checkSize;
  function watch(model, {limit, crlf, bom, bytes}) {
    let accepted = original, reverting = false;
    const budget = limit - (bom ? 3 : 0);
    let ceiling = bytes - (bom ? 3 : 0);
    checkSize = event => {
      if (composing || reverting || model.isDisposed()) return;
      const value = model.getValue();
      // An inserted UTF-16 unit costs at most three bytes, including LF
      // saved as CRLF. Only encode the file near the limit or after IME.
      let next = event && Number.isSafeInteger(ceiling)
        ? event.changes.reduce((sum, c) => sum + c.text.length * 3 - c.rangeLength, ceiling)
        : value.length * 3;
      if (next >= budget - 64)
        next = utf8.encode(value).length + (crlf ? model.getLineCount() - 1 : 0);
      if (next > budget) {
        reverting = true;
        showLimit(true);
        // Wait for the current command to finish recording its undo entry.
        queueMicrotask(async () => {
          if (model.isDisposed()) return;
          try { await model.undo(); }
          catch { /* A grouped command may have no independent undo entry. */ }
          if (!model.isDisposed() && model.getValue() !== accepted) model.setValue(accepted);
          reverting = false;
        });
        return;
      }
      if (next >= budget - 64) model.pushStackElement();
      ceiling = next;
      accepted = value;
      edited = true;
      showLimit(false);
      changed(model, value);
    };
  }
  function lock(value) {
    locked = value;
    editor.updateOptions({readOnly:readOnly || locked});
  }
  // Monaco detects extensions, special filenames and first-line markers.
  // Only fill gaps for common shell startup files and extensionless scripts.
  function languageHint({plainText, name, text}) {
    if (plainText) return 'plaintext';
    if (/^\.(?:bashrc|zshrc|profile|bash_profile)$|\.(?:zsh|ksh)$/i.test(name)) return 'shell';
    if (/^(?:Dockerfile\..+|Containerfile)$/i.test(name)) return 'dockerfile';
    if (/\.(?:ino|inl|ipp)$/i.test(name)) return 'cpp';
    if (/\.(?:cfg|conf|service|timer|env)$/i.test(name)) return 'ini';
    if (name.includes('.') || !text.startsWith('#!')) return undefined;
    const first = text.slice(2,258).split(/[\r\n]/,1)[0].trim().split(/\s+/);
    let command = first.shift().split('/').pop();
    if (command === 'env') command = first.find(s => !s.startsWith('-') && !s.includes('='));
    if (/^(?:sh|bash|dash|ksh|zsh)$/.test(command)) return 'shell';
    if (/^python(?:[23](?:\.\d+)?)?$/.test(command)) return 'python';
    if (/^node(?:js)?$/.test(command)) return 'javascript';
    if (command === 'pwsh') return 'powershell';
    if (['ruby','perl','lua','php'].includes(command)) return command;
    return undefined;
  }
  function load(data) {
    const keepPrevious = parked;
    id = data.id;
    const uri = Monaco.Uri.from({scheme:'inmemory',authority:String(id),path:'/' + data.name});
    const cached = api.getModel(uri);
    if (!cached && data.text === null) { post('missing'); return; }
    labels = data.labels;
    cursor.title = labels.goToLine || 'Go to line (Ctrl+G)';
    document.documentElement.lang = data.lang;
    readOnly = !!data.readOnly;
    original = cached ? cached.getValue() : data.text;
    dirty = edited = locked = parked = limited = composing = false;

    // The host has already decoded the file's optional BOM. Any leading
    // U+FEFF left in this string is content, including on a read-only page.
    const model = cached || api.createModel(original, languageHint(data), uri);
    const language = model.getLanguageId();
    const title = language === 'plaintext' ? 'TXT' :
      (Monaco.languages.getLanguages().find(item => item.id === language)?.aliases?.[0] || language);
    document.querySelector('#format').textContent = title + '   ·   ' + data.format;
    if (!cached && original.startsWith('\uFEFF')) model.applyEdits([{ range:new Range(1,1,1,1), text:'\uFEFF' }]);
    model.updateOptions({trimAutoWhitespace:false});
    watch(model, data);
    const options = { readOnly, ariaLabel:data.name };
    if (!editor) {
      editor = api.create(document.querySelector('main'), {
        ...options, model, theme, editContext:false, automaticLayout:true,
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
      editor.onDidChangeModelContent(event => checkSize(event));
      editor.onDidCompositionStart(() => { editor.pushUndoStop(); composing = true; });
      editor.onDidCompositionEnd(() => { composing = false; checkSize(); });
    } else {
      const previous = editor.getModel();
      editor.updateOptions(options);
      editor.setModel(model);
      if (!keepPrevious && previous !== model) previous.dispose();
    }
    editor.layout();
    if (data.viewState) editor.restoreViewState(data.viewState);
    editor.render(true);
    position();
    if (data.focus) editor.focus();
    post('loaded');
  }

  // Chromium's EditContext can split a single text insertion into individual
  // keystrokes. Use the textarea path and keep a committed string atomic.
  document.addEventListener('beforeinput', event => {
    if (!editor || composing || event.isComposing || !event.cancelable ||
        event.inputType !== 'insertText' || !(event.data?.length > 1) ||
        !editor.hasTextFocus()) return;
    event.preventDefault();
    if (readOnly || locked) return;
    editor.pushUndoStop();
    editor.executeEdits('sftp',editor.getSelections().map(range =>
      ({range,text:event.data,forceMoveMarkers:true})));
    editor.pushUndoStop();
  },true);
  const find = () => editor.trigger('sftp','actions.find');
  const jump = () => { if (editor && !locked) post('goToLine'); };
  cursor.addEventListener('click',jump);
  document.addEventListener('keydown', event => {
    if (!editor) return;
    const tab = ['NextTab','PreviousTab','NewSerialTab','ReopenSerialTab'].find(name => matches(name,event));
    const save = matches('SftpSave',event), go = matches('GoTo',event);
    const previous = matches('SearchPrevious',event), next = matches('SearchNext',event);
    if (!tab && !save && !go && !previous && !next && !matches('SearchFocus',event)) return;
    event.preventDefault();
    event.stopPropagation();
    if (event.repeat && !previous && !next) return;
    if (tab) post('shortcut',{action:tab});
    else if (save) { if (dirty && !locked && !readOnly) post('save'); }
    else if (go) jump();
    else if (previous || next) editor.trigger('sftp', previous ? 'editor.action.previousMatchFindAction' : 'editor.action.nextMatchFindAction');
    else find();
  },true);

  host.addEventListener('message', ({data}) => {
    if (data.type === 'theme') {
      theme = data.light ? 'vs' : 'vs-dark';
      document.documentElement.classList.toggle('light',data.light);
      api.setTheme(theme);
    } else if (data.type === 'dispose') {
      const model = api.getModels().find(m => m.uri.authority === String(data.id));
      if (model && model !== editor?.getModel()) model.dispose();
    } else if (data.type === 'load') {
      try { load(data); } catch { post('failed'); }
    } else if (editor) {
      const model = editor.getModel();
      if (data.type === 'focus') editor.focus();
      else if (data.type === 'resume' && parked) { parked = false; lock(false); }
      else if (data.type === 'find') find();
      else if (data.type === 'goToLine' && !locked && Number.isInteger(data.line) &&
               data.line >= 1 && data.line <= model.getLineCount()) {
        editor.setPosition({lineNumber:data.line,column:1});
        editor.revealLineInCenterIfOutsideViewport(data.line);
        editor.focus();
      } else if (data.type === 'finish') {
        if (data.saved) {
          original = model.getValue();
          editor.pushUndoStop();
        }
        lock(false);
        changed(model);
      }
    }
  });
  post('ready');
  return {
    lines() { return [editor.getPosition().lineNumber,editor.getModel().getLineCount()]; },
    snapshot() { parked = false; lock(true); return editor.getModel().getValue(); },
    dirty() { return dirty || composing; },
    park() {
      // Never transfer edited models, even after saving. They own undo history.
      if (!editor || edited || locked || composing || document.querySelector('.find-widget.visible')) return null;
      const state = editor.saveViewState();
      if (state) { parked = true; lock(true); }
      return state;
    }
  };
})();

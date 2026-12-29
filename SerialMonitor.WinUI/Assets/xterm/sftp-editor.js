'use strict';

const remoteEditor = (() => {
  const host = window.chrome.webview;
  const {editor: api} = Monaco;
  const cursor = document.querySelector('#cursor');
  const encoding = document.querySelector('#encoding');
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
  let editor, active, view, theme = 'vs-dark';
  let menuRequest = 0;

  let positionQueued = false, countTimer;
  function position() {
    // Restoring a tab also raises a selection event. Read the final state once.
    if (positionQueued) return;
    positionQueued = true;
    queueMicrotask(updatePosition);
  }

  function updatePosition() {
    positionQueued = false;
    clearTimeout(countTimer);
    const model = editor.getModel(), p = editor.getPosition();
    if (!active || !p || !model) return;
    const {line,column} = active.labels;
    const label = line + ' ' + p.lineNumber + '  ·  ' + column + ' ' + p.column;
    const ranges = editor.getSelections().filter(range => !range.isEmpty());
    if (!ranges.length) {
      cursor.textContent = label;
      return;
    }

    // Counting code points can walk every selected line. Debounce large
    // selections and yield between chunks so dragging and tab changes win.
    let index = 0, count = 0;
    function countSelection() {
      const start = performance.now();
      while (index < ranges.length) {
        const r = ranges[index];
        if (r.endLineNumber - r.startLineNumber > 8192) {
          const next = r.startLineNumber + 8192;
          count += model.getCharacterCountInRange(new Monaco.Range(r.startLineNumber,r.startColumn,next,1));
          ranges[index] = new Monaco.Range(next,1,r.endLineNumber,r.endColumn);
        } else {
          count += model.getCharacterCountInRange(r);
          index++;
        }
        if (index < ranges.length && performance.now() - start >= 5) {
          countTimer = setTimeout(countSelection,0);
          return;
        }
      }
      cursor.textContent = label + ' (' + count.toLocaleString() + sftpUi.selected + ')';
    }
    if (ranges.length > 1 || model.getValueLengthInRange(ranges[0]) > 65536) {
      cursor.textContent = label;
      countTimer = setTimeout(countSelection,120);
    } else countSelection();
  }

  function fontSize(value) {
    const size = Number(value);
    return Number.isInteger(size) && size >= 10 && size <= 32 ? size : defaultSize;
  }

  function resize(size) {
    size = Math.max(10, Math.min(32, size));
    reflow({fontSize:size, lineHeight:Math.round(size * 1.5)});
    sizeButton.textContent = size + 'px';
    smaller.disabled = size === 10;
    larger.disabled = size === 32;
  }

  function zoom(delta) {
    resize(delta ? editor.getRawOptions().fontSize + delta : defaultSize);
    try { localStorage.setItem(sizeKey, editor.getRawOptions().fontSize); } catch { /* Storage is optional. */ }
  }

  function reflow(options) {
    // Reflow can push the caret many screens away on a long line. Don't
    // scroll back to it if the reader had already scrolled elsewhere.
    const position = editor.getPosition();
    const before = position && editor.getScrolledVisiblePosition(position);
    const {contentLeft,contentWidth,height} = editor.getLayoutInfo();
    editor.updateOptions(options);
    if (before && before.top >= 0 && before.top < height && before.left >= contentLeft &&
        before.left < contentLeft + contentWidth)
      editor.revealPositionInCenterIfOutsideViewport(position);
  }

  function toggleDisplay(option) {
    if (!active || active.composing || active.moving) return;
    const enabled = option === 'sticky' ? active.sticky :
      option === 'bracketGuides' ? active.display.bracketGuides ?? true : active.display[option];
    active.display[option] = !enabled;
    reflow(active.displayOptions);
  }

  function registerCommands(labels) {
    // Register once per surface. Commands always act on the current model.
    for (const [id, label, option] of [
      ['editor.action.toggleWordWrap', labels.wordWrap || 'Toggle Word Wrap', 'wordWrap'],
      ['editor.action.toggleMinimap', labels.minimap || 'Toggle Minimap', 'minimap'],
      ['sftp.stickyScroll', sftpUi.sticky, 'sticky'],
      ['sftp.bracketGuides', sftpUi.brackets, 'bracketGuides'],
      ['editor.action.toggleRenderWhitespace', labels.whitespace || 'Toggle Render Whitespace', 'whitespace']
    ]) editor.addAction({id, label, run:() => toggleDisplay(option)});
    editor.addAction({id:'sftp.goToLine', label:labels.goToLine || 'Go to Line', run:jump});
    // Monaco exposes these two commands even when it would refuse the edit.
    for (const id of ['editor.action.removeBrackets', 'editor.action.startFindReplaceAction']) {
      const action = editor.getAction(id);
      editor.addAction({id, label:action.label, precondition:'!editorReadonly', run:() => action.run()});
    }
  }

  function commands() {
    if (!active || active.composing || active.moving) return;
    editor.focus();
    editor.trigger('sftp','editor.action.quickCommand');
  }

  function dismissCommands() {
    if (document.activeElement?.closest('.quick-input-widget'))
      editor.trigger('sftp','quickInput.hide');
  }

  function create() {
    let size = defaultSize;
    try { size = fontSize(localStorage.getItem(sizeKey)); } catch { /* Use the default. */ }
    editor = api.create(document.querySelector('main'), {
      model:null, readOnly:true, theme, editContext:false, automaticLayout:true, contextmenu:false,
      fontFamily:'"JetBrains Mono", Consolas, "Malgun Gothic", monospace', fontSize:size, lineHeight:Math.round(size * 1.5),
      fontLigatures:false, padding:{top:9,bottom:9}, minimap:{enabled:false}, stickyScroll:{enabled:false},
      scrollBeyondLastLine:false, maxTokenizationLineLength:2000, folding:true,
      bracketPairColorization:{enabled:true}, renderLineHighlight:'all',
      links:false, dragAndDrop:false, dropIntoEditor:{enabled:false}, pasteAs:{enabled:false},
      quickSuggestions:false, wordBasedSuggestions:'currentDocument', suggestOnTriggerCharacters:false,
      unusualLineTerminators:'off', trimAutoWhitespace:false, formatOnPaste:false, formatOnType:false,
      unicodeHighlight:{nonBasicASCII:false}, find:{addExtraSpaceOnTop:false}
    });
    view = new SftpView(editor,() => active,() => {
      if (active?.online && !active.blocked && !active.composing) post('compareRemote',active.id);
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
      active.changeEol(eol.value === 'CRLF');
      editor.focus();
    });
    // Monaco clears the palette context on a later blur callback. Until then
    // navigation keys can still target the hidden list. Override only while
    // the text area owns focus, then inherit Monaco's context again.
    const quickInput = editor.createContextKey('inQuickInput', undefined);
    editor.onDidFocusEditorText(() => quickInput.set(false));
    editor.onDidBlurEditorText(() => quickInput.reset());

    // The native flyout briefly blurs the whole WebView. Only invalidate the
    // request if another control takes focus inside the page.
    document.addEventListener('focusin', () => {
      if (!editor.hasTextFocus()) menuRequest++;
    });
    editor.onDidChangeModelContent(event => {
      menuRequest++;
      if (event.isEolChange || event.isUndoing || event.isRedoing) updateEol();
    });
    editor.onDidChangeCursorSelection(() => { menuRequest++; position(); });
    // Let WebView2 supply its real edit commands for search and palette inputs.
    // Elsewhere Monaco handles right-click positioning before the event bubbles.
    document.addEventListener('contextmenu', event => {
      if (event.target.matches('input, textarea') && event.target.closest('.find-widget, .quick-input-widget'))
        event.stopPropagation();
      else event.preventDefault();
    },true);
    document.addEventListener('contextmenu', event => {
      if (editor.getDomNode().contains(event.target) && !event.target.closest('.find-widget, .quick-input-widget, .suggest-widget'))
        showMenu(event.clientX,event.clientY);
    });
    // Both Shift+F10 and the palette should open the same native menu.
    const menuId = 'editor.action.showContextMenu';
    editor.addAction({
      id:menuId, label:editor.getAction(menuId).label, keybindingContext:'editorTextFocus',
      keybindings:[Monaco.KeyMod.Shift | Monaco.KeyCode.F10],
      run:() => {
        const p = editor.getScrolledVisiblePosition(editor.getPosition());
        if (p) showMenu(p.left,p.top + p.height);
      }
    });
    editor.onDidCompositionStart(() => {
      menuRequest++;
      if (active) active.composing = true;
    });
    editor.onDidCompositionEnd(() => {
      const doc = active;
      if (!doc) return;
      doc.composing = false;
      if (!doc.pendingSave) return;
      doc.pendingSave = false;
      queueMicrotask(() => {
        if (active === doc && !doc.blocked && !doc.composing && doc.dirty) post('save',doc.id);
      });
    });
  }

  function showMenu(x,y) {
    if (!active || active.composing) return;
    const change = editor.getAction('editor.action.changeAll');
    post('contextMenuRequested',active.id,{
      request:++menuRequest, x:x * devicePixelRatio, y:y * devicePixelRatio,
      writable:!active.blocked, undo:active.model.canUndo(), redo:active.model.canRedo(), wordWrap:active.display.wordWrap,
      changeAll:change?.isSupported() ? change.label : null
    });
  }

  function currentMenu({id,request}) {
    return active && active.id === id && request === menuRequest && !active.composing;
  }

  function runMenu(message) {
    if (!currentMenu(message)) return;
    const {action,text} = message;
    // The WinUI flyout can close one message before WebView2 regains focus.
    // Chromium rejects Monaco's copy/cut command while another window has focus.
    if (!document.hasFocus()) {
      window.addEventListener('focus', () => runMenu(message), {once:true,signal:AbortSignal.timeout(1000)});
      return;
    }
    menuRequest++;
    if (action === 'wordWrap') {
      editor.focus();
      return toggleDisplay('wordWrap');
    }
    if (action === 'commands') return commands();
    if (action === 'compare') return view.showComparison();
    if (action === 'compareRemote') return editor.trigger('sftp','sftp.remoteCompare');
    if (active.blocked && action !== 'copy' && action !== 'selectAll') return;
    editor.focus();
    if (action === 'paste') {
      if (!text) return;
      // Use the same size checks, multi-cursor handling and undo path as Ctrl+V.
      const data = new DataTransfer();
      data.setData('text/plain',text);
      document.activeElement.dispatchEvent(new ClipboardEvent('paste',{
        clipboardData:data, bubbles:true, cancelable:true
      }));
    } else if (action === 'copy' || action === 'cut') {
      editor.trigger('contextmenu',action === 'copy' ? 'editor.action.clipboardCopyAction' : 'editor.action.clipboardCutAction');
    } else if (action === 'changeAll') editor.trigger('contextmenu','editor.action.changeAll');
    else if (action === 'selectAll') editor.trigger('contextmenu','editor.action.selectAll');
    else if (action === 'undo' || action === 'redo') editor.trigger('contextmenu',action);
  }

  function updateEncoding() {
    if (!active) return;
    encoding.textContent = active.format;
    encoding.title = (active.labels.encoding || 'File encoding') + ' · ' + active.format;
    encoding.setAttribute('aria-label',encoding.title);
    encoding.disabled = active.blocked;
  }

  function updateEol() {
    if (!active) return;
    eol.value = active.crlf ? 'CRLF' : 'LF';
    eol.disabled = active.blocked;
  }

  function show(doc, focus) {
    menuRequest++;
    if (!editor.getAction('sftp.goToLine')) registerCommands(doc.labels);
    if (active && active !== doc) {
      view.compare.close();
      dismissCommands();
      active.viewState = editor.saveViewState();
      active.composing = false;
      active.pendingSave = false;
      editor.trigger('sftp','closeFindWidget');
    }
    active = doc;
    if (editor.getModel() !== doc.model) {
      // Avoid rewrapping the outgoing file with the next tab's options.
      if (editor.getModel()) editor.setModel(null);
      editor.updateOptions({readOnly:doc.blocked, ariaLabel:doc.name, ...doc.displayOptions});
      editor.setModel(doc.model);
    }
    document.documentElement.lang = doc.lang;
    cursor.title = doc.labels.goToLine || 'Go to line (Ctrl+G)';
    smaller.title = doc.labels.smaller || 'Decrease font size';
    larger.title = doc.labels.larger || 'Increase font size';
    sizeButton.title = doc.labels.resetSize || 'Reset font size (13px)';
    view.update();
    updateEncoding();
    eol.title = doc.labels.eol || 'Select end of line sequence';
    eol.setAttribute('aria-label', eol.title);
    updateEol();
    editor.layout();
    if (doc.viewState) editor.restoreViewState(doc.viewState);
    doc.viewState = null;
    position();
    if (focus) editor.focus();
  }

  function dispose(doc) {
    if (!doc) return;
    if (doc === active) {
      clearTimeout(countTimer);
      view.compare.close();
      dismissCommands();
      active = null;
      editor.setModel(null);
    }
    documents.delete(doc.id);
    doc.model.dispose();
  }

  // Monaco's default spread mode assigns matching rows to separate cursors.
  // Only count rows when a full copy at every cursor would be unsafe.
  function spreadsAcrossCursors(data, text, cursors) {
    const meta = data.getData('vscode-editor-data');
    if (meta) {
      try {
        const source = JSON.parse(meta);
        if (source?.version === 1 && Array.isArray(source.multicursorText) &&
            source.multicursorText.length === cursors) return true;
        if (source?.isFromEmptySelection) return false;
      } catch { return false; }
    }
    let rows = 0;
    for (let i = 0; i < text.length; i++) {
      if (text[i] !== '\r' && text[i] !== '\n') continue;
      if (++rows > cursors) return false;
      if (text[i] === '\r' && text[i+1] === '\n') i++;
    }
    if (!text.endsWith('\n') && !text.endsWith('\r')) rows++;
    return rows === cursors;
  }

  document.addEventListener('paste', event => {
    if (!active || active.blocked || !editor.hasTextFocus() || !event.clipboardData || !event.cancelable) return;
    const text = event.clipboardData.getData('text/plain');
    const cursors = editor.getSelections().length;
    const max = 16 * 1024 * 1024;
    if (text.length * cursors <= max ||
        (text.length <= max && spreadsAcrossCursors(event.clipboardData,text,cursors))) return;
    event.preventDefault();
    event.stopImmediatePropagation();
    active.limited = null; // Refresh the notice on the next edit.
    active.notify('pasteLimit');
  },true);

  const find = () => editor.trigger('sftp','actions.find');
  const jump = () => { if (active && !active.locked) post('goToLine',active.id); };
  cursor.addEventListener('click',jump);
  encoding.addEventListener('click', () => {
    if (active && !active.blocked && !active.composing) post('encoding',active.id);
  });
  document.addEventListener('keydown', event => {
    if (!active) return;
    if (view.compare.doc && matches('SearchCancel',event) && !event.target.closest?.('.find-widget')) {
      event.preventDefault();
      event.stopPropagation();
      view.compare.close(true);
      return;
    }
    if (view.compare.doc && !matches('NextTab',event) && !matches('PreviousTab',event) &&
        !matches('NewSerialTab',event) && !matches('ReopenSerialTab',event)) return;
    const wrap = matches('SftpWordWrap',event);
    if (wrap || matches('SftpCommandPalette',event)) {
      event.preventDefault();
      event.stopPropagation();
      if (event.repeat) return;
      if (wrap) toggleDisplay('wordWrap');
      else commands();
      return;
    }
    const tab = ['NextTab','PreviousTab','NewSerialTab','ReopenSerialTab'].find(name => matches(name,event));
    const save = matches('SftpSave',event) || (active.composing && serialMonitorShortcuts.composingSave(event));
    const go = matches('GoTo',event);
    const previous = matches('SearchPrevious',event), next = matches('SearchNext',event);
    if (!tab && !save && !go && !previous && !next && !matches('SearchFocus',event)) return;
    event.preventDefault();
    event.stopPropagation();
    if (event.repeat && !previous && !next) return;
    if (tab) post('shortcut',active.id,{action:tab});
    else if (save) {
      if (active.blocked) return;
      if (active.composing) active.pendingSave = true;
      else if (active.dirty) post('save',active.id);
    }
    else if (go) jump();
    else if (previous || next) editor.trigger('sftp', previous ? 'editor.action.previousMatchFindAction' : 'editor.action.nextMatchFindAction');
    else find();
  },true);

  host.addEventListener('sharedbufferreceived', event => {
    const {header,draftOffset} = event.additionalData ?? {};
    const buffer = event.getBuffer();
    try {
      if (!header || (header.action === 'paste' && !currentMenu(header))) return;
      if (header.type === 'comparison' && header.id !== active?.id) return;
      const decoder = new TextDecoder('utf-16le',{ignoreBOM:true});
      const end = draftOffset < 0 ? buffer.byteLength : draftOffset * 2;
      const target = header.type === 'comparison' ? header.other : header;
      target.text = decoder.decode(new Uint8Array(buffer,0,end));
      if (draftOffset >= 0) header.transfer.draft = decoder.decode(new Uint8Array(buffer,end));
    } catch {
      if (header.type === 'load') post('failed',header.id,{load:header.load});
      return;
    } finally {
      host.releaseBuffer(buffer);
    }
    receive(header);
  });

  host.addEventListener('message', ({data}) => receive(data));
  function receive(data) {
    const {type,id} = data;
    const doc = documents.get(id);
    if (type === 'theme') {
      const next = data.light ? 'vs' : 'vs-dark';
      if (theme === next) return;
      theme = next;
      document.documentElement.classList.toggle('light',data.light);
      if (editor) api.setTheme(theme);
    } else if (type === 'dispose') dispose(doc);
    else if (type === 'offline' && doc) {
      doc.online = false;
      if (doc === active) view.update();
    }
    else if (type === 'load' || type === 'show') {
      try {
        if (type === 'load') {
          dispose(doc);
          documents.set(id,new SftpDocument(data,post,doc?.display));
        }
        const next = documents.get(id);
        if (data.show !== false) show(next,data.focus);
        next.load = data.load;
        post('loaded',id,{load:data.load});
      } catch { post('failed',id,{load:data.load}); }
    } else if (type === 'resume' && doc?.moving) {
      doc.moving = false;
      if (active === doc) setReadOnly(doc);
    } else if (type === 'finish' && doc) {
      doc.finish(data.saved, data.encoding);
      if (active === doc) setReadOnly(doc);
    } else if (active && (id == null || active.id === id)) {
      if (type === 'cancelMenu') menuRequest++;
      else if (type === 'focus') (view.compare.diff?.getModifiedEditor() || editor).focus();
      else if (type === 'comparison' && doc === active) view.showComparison(data.other);
      else if (type === 'contextMenuResult' && data.action === 'paste') runMenu(data);
      else if (type === 'find') (view.compare.diff?.getModifiedEditor() || editor).trigger('sftp','actions.find');
      else if (type === 'goToLine' && !active.locked && Number.isInteger(data.line) &&
               data.line >= 1 && data.line <= active.model.getLineCount()) {
        view.compare.close();
        editor.setPosition({lineNumber:data.line,column:1});
        editor.revealLineInCenterIfOutsideViewport(data.line);
        editor.focus();
      }
    }
  }
  function setReadOnly(doc) {
    menuRequest++;
    if (doc.blocked) view.compare.close();
    if (doc.blocked) dismissCommands();
    editor.updateOptions({readOnly:doc.blocked});
    view.update();
    updateEncoding();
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
  start().catch(() => post('startupFailed'));
  return {
    runMenu,
    loaded(id) { return documents.get(id)?.load ?? null; },
    lines(id = active?.id) {
      return active?.id === id ? [editor.getPosition().lineNumber,active.model.getLineCount()] : null;
    },
    snapshot(id = active?.id, converting = false) {
      const doc = lock(id);
      if (!doc) return null;
      // The target encoding may fit even when the current encoding is too large.
      // C# checks the exact target byte count before uploading.
      if (converting ? doc.model.getValueLength() > doc.limit : doc.checkSize(true)) return false;
      return {text:doc.text, crlf:doc.crlf};
    },
    snapshotForEncoding(id) { return this.snapshot(id, true); },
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
      return {viewState:active === doc ? editor.saveViewState() : doc.viewState, display:doc.display};
    },
    transfer(id) {
      const doc = documents.get(id);
      if (!doc || doc.composing || doc.locked) return null;
      return {viewState:doc === active ? editor.saveViewState() : doc.viewState, display:doc.display,
        draft:doc.dirty ? doc.text : null, crlf:doc.crlf};
    }
  };
})();

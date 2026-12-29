'use strict';

const remoteEditor = (() => {
  const cm = CodeMirror, t = cm.tags, host = window.chrome.webview;
  const post = (type, fields = {}) => host.postMessage({ type, ...fields });
  const lock = new cm.Compartment();
  const syntax = new cm.Compartment();
  // Ligature shaping can stall horizontal and vertical scrolling even without
  // syntax spans. Scope the cheaper rendering to the same dense documents.
  const skipped = cm.EditorView.contentAttributes.of({ class: 'dense' });
  const utf8 = new TextEncoder();
  const byteCounts = new WeakMap();
  const paint = cm.HighlightStyle.define([
    { tag: [t.variableName, t.propertyName, t.attributeName, t.labelName], color: 'var(--key)' },
    { tag: [t.string, t.character, t.attributeValue, t.regexp, t.monospace], color: 'var(--string)' },
    { tag: [t.number, t.color, t.unit, t.inserted], color: 'var(--number)' },
    { tag: [t.keyword, t.bool, t.null, t.atom, t.modifier, t.tagName, t.heading], color: 'var(--keyword)' },
    { tag: [t.controlKeyword, t.meta, t.macroName, t.annotation, t.deleted], color: 'var(--directive)' },
    { tag: [t.typeName, t.className, t.namespace], color: 'var(--type)' },
    { tag: [t.definition(t.variableName), t.standard(t.variableName), t.function(t.variableName),
      t.function(t.propertyName)], color: 'var(--function)' },
    { tag: t.comment, color: 'var(--comment)' }
  ]);
  let view, original, dirty = false, locked = false, readOnly = false, labels;
  const matches = (action, event) => serialMonitorShortcuts.matches(action, event);
  const cursor = document.querySelector('#cursor');
  function askLine() {
    if (view && !locked) post('goToLine');
  }
  cursor.addEventListener('click', askLine);
  const position = state => {
    const offset = state.selection.main.head, line = state.doc.lineAt(offset);
    cursor.textContent = labels.line + ' ' + line.number + '  ·  ' + labels.column + ' ' + (offset - line.from + 1);
  };
  function changed() {
    const now = !view.state.doc.eq(original);
    if (dirty !== now) post('dirty', { value: dirty = now });
  }
  function fits(tr, data) {
    // CodeMirror stores LF without a BOM. Reserve the bytes added on save.
    const doc = tr.newDoc, previous = tr.startState.doc;
    const budget = data.limit - (data.bom ? 3 : 0) - (data.crlf ? doc.lines - 1 : 0);
    if (doc.length > budget) return false;
    if (doc.length * 3 <= budget) return true; // At most three UTF-8 bytes per UTF-16 unit.

    // Immutable document keys also work across undo. Only encode the changed
    // ranges when typing near the limit, without retaining old documents.
    let bytes = byteCounts.get(previous);
    if (bytes === undefined) bytes = utf8.encode(doc.toString()).length;
    else tr.changes.iterChanges((from, to, _start, _end, inserted) => {
      bytes += utf8.encode(inserted.toString()).length - utf8.encode(previous.sliceString(from, to)).length;
    });
    if (bytes > budget) return false;
    byteCounts.set(doc, bytes);
    return true;
  }
  function createPanel(editor) {
    const dom = document.querySelector('#search').content.firstElementChild.cloneNode(true);
    const field = dom.querySelector('input');
    field.placeholder = labels.find;
    field.setAttribute('aria-label', labels.find);
    field.value = editor.state.sliceDoc(editor.state.selection.main.from, editor.state.selection.main.to).slice(0, 256);
    const update = () => editor.dispatch({ effects: cm.setSearchQuery.of(new cm.SearchQuery({
      search: field.value, literal: true
    })) });
    const go = previous => {
      update();
      (previous ? cm.findPrevious : cm.findNext)(editor);
    };
    field.addEventListener('input', update);
    field.addEventListener('keydown', e => {
      const back = matches('SearchSubmitPrevious', e);
      if (back || matches('SearchSubmitNext', e)) { e.preventDefault(); go(back); }
    });
    for (const name of ['previous', 'next', 'close']) {
      const button = dom.querySelector('.' + name);
      button.title = labels[name];
      button.setAttribute('aria-label', button.title);
      button.onclick = () => name === 'close' ? cm.closeSearchPanel(editor) : go(name === 'previous');
    }
    return { dom, top: true, mount() { queueMicrotask(update); } };
  }
  // Only enable syntax, not completion, automatic tag insertion or language keymaps.
  const languages = new Map([
    ['json', cm.jsonLanguage], ['js', cm.javascriptLanguage], ['jsx', cm.jsxLanguage],
    ['ts', cm.typescriptLanguage], ['tsx', cm.tsxLanguage], ['html', cm.htmlLanguage],
    ['css', cm.cssLanguage], ['markdown', cm.markdownLanguage]
  ]);
  const largeSources = new Map([
    ['js', cm.StreamLanguage.define(cm.streams.javascript)],
    ['ts', cm.StreamLanguage.define(cm.streams.typescript)],
    ['json', cm.StreamLanguage.define(cm.streams.json)]
  ]);
  const streams = {
    ...cm.streams, sh: cm.streams.shell, ini: cm.streams.properties, sql: cm.streams.standardSQL,
    batch: {
      token(stream) {
        if (stream.eatSpace()) return null;
        if (stream.match(/^(?:@?rem\b|::).*/i)) return 'comment';
        if (stream.match(/^:[\w.-]+/)) return 'def';
        if (stream.match(/^@?(?:echo|set|setlocal|endlocal|for|in|do|if|else|goto|call|exit|cd|copy|move|del|pause|start|errorlevel|exist)\b/i))
          return 'keyword';
        if (stream.match(/^(?:%[\w.]+%|!\w+!|%[%~]?\w)/)) return 'variableName';
        if (stream.match(/^"[^"]*"?/)) return 'string';
        if (!stream.eatWhile(/[\w.-]/)) stream.next();
        return null;
      }
    },
    make: {
      token(stream) {
        if (stream.eatSpace()) return null;
        if (stream.match(/^#.*/)) return 'comment';
        if (stream.match(/^(?:-?include|ifdef|ifndef|ifeq|ifneq|endif|else|export|override|define|endef)\b/)) return 'keyword';
        if (stream.match(/^\$(?:\([^)]*\)|\{[^}]*\}|.)/)) return 'variableName';
        if (stream.match(/^(?:"(?:[^"\\]|\\.)*"|'[^']*')/)) return 'string';
        if (stream.match(/^[\w./%-]+/)) {
          if (stream.match(/^\s*[:?+]?=/, false)) return 'variableName';
          if (stream.match(/^\s*:/, false)) return 'def';
        } else stream.next();
        return null;
      }
    },
    log: {
      token(stream) {
        if (stream.match(/^(?:ERROR|FATAL|FAIL|PANIC)\b/i)) return 'keyword';
        if (stream.match(/^(?:WARN|WARNING)\b/i)) return 'number';
        if (stream.match(/^(?:INFO|OK|PASS)\b/i)) return 'string';
        if (stream.match(/^\d{2}:\d{2}:\d{2}(?:\.\d+)?/)) return 'propertyName';
        stream.match(/^\w+/) || stream.next();
        return null;
      }
    }
  };
  function language(kind) {
    if (!languages.has(kind)) {
      if (kind === 'php') languages.set(kind, cm.php({ baseLanguage: cm.htmlLanguage }).language);
      else if (Object.hasOwn(streams, kind)) languages.set(kind, cm.StreamLanguage.define(streams[kind]));
      else return [];
    }
    return languages.get(kind);
  }
  // A few visible lines of generated code can expand to tens of thousands of
  // spans. Look for >8 Ki UTF-16 units in any 48 lines, including a single line.
  // Jump over all the windows that fit, without flattening the document.
  function dense(doc, from, to) {
    const width = 8192, rows = 48;
    if (doc.length <= width) return false;
    let first = Math.max(1, doc.lineAt(from).number - rows + 1);
    const last = doc.lineAt(to).number;
    while (first <= last) {
      const edge = doc.line(first).from + width;
      if (edge >= doc.length) break;
      const line = doc.lineAt(edge).number;
      if (line - first < rows) return true;
      first = line - rows + 1;
    }
    return false;
  }
  const largeSource = 128 * 1024;
  const maxParagraph = 128 * 1024;
  // Markdown parses an entire paragraph in one step, even across short lines.
  function longParagraph(doc, from, to) {
    if (doc.length <= maxParagraph) return false;
    const text = doc.sliceString(Math.max(0, from - maxParagraph), Math.min(doc.length, to + maxParagraph));
    let start = 0, end;
    while ((end = text.indexOf('\n\n', start)) !== -1) {
      if (end - start > maxParagraph) return true;
      start = end + 2;
    }
    return text.length - start > maxParagraph;
  }
  function highlighting(kind, doc, changes) {
    if (kind === 'txt') return [];
    const heavy = (from, to) => dense(doc, from, to) || (kind === 'markdown' && longParagraph(doc, from, to));
    let skip = false;
    if (changes) changes.iterChangedRanges((_a, _b, from, to) => { skip ||= heavy(from, to); });
    else skip = heavy(0, doc.length);
    if (skip) return skipped;
    if (doc.length > largeSource && largeSources.has(kind)) return largeSources.get(kind);
    return language(kind);
  }
  function adjustSyntax(kind) {
    return cm.EditorState.transactionExtender.of(tr => {
      if (!tr.docChanged || kind === 'txt') return null;
      // Reconfigure before the parser sees a large paste. Only a previously
      // skipped document needs a full recheck to safely restore highlighting.
      const previous = syntax.get(tr.startState);
      const next = highlighting(kind, tr.newDoc, previous === skipped ? null : tr.changes);
      return next === previous ? null : { effects: syntax.reconfigure(next) };
    });
  }
  function showFormat(format, mode) {
    document.querySelector('#format').textContent = mode === skipped
      ? (labels.skipped || 'Highlighting skipped') + '   ·   ' + format : format;
  }
  function load(data) {
    labels = data.labels;
    cursor.title = labels.goToLine || 'Go to line (Ctrl+G)';
    readOnly = !!data.readOnly;
    const { limit, bom, crlf } = data;
    const budget = { limit, bom, crlf };
    let limited = false;
    const showLimit = value => {
      if (limited !== value) post('limit', { value: limited = value });
    };
    document.documentElement.lang = data.lang;
    document.documentElement.classList.toggle('log', data.kind === 'log');
    const { kind, format } = data;
    const doc = cm.Text.of(data.text.split('\n'));
    const mode = highlighting(kind, doc);
    showFormat(format, mode);
    const state = cm.EditorState.create({ doc, extensions: [
      cm.lineNumbers(), cm.highlightActiveLine(), cm.highlightActiveLineGutter(), cm.drawSelection(),
      readOnly ? [] : cm.history({ minDepth: 24 }), cm.keymap.of([...cm.historyKeymap, ...cm.defaultKeymap]),
      cm.bracketMatching(), syntax.of(mode), adjustSyntax(kind), cm.syntaxHighlighting(paint),
      cm.search({ top: true, createPanel }), lock.of(cm.EditorState.readOnly.of(readOnly)),
      cm.EditorView.editable.of(!readOnly),
      cm.EditorView.contentAttributes.of({
        'aria-label': data.name, 'aria-readonly': String(readOnly), spellcheck: 'false', tabindex: '0'
      }),
      cm.EditorState.transactionFilter.of(tr => {
        if (!tr.docChanged) return tr;
        if (readOnly || locked) return [];
        if (!fits(tr, budget)) {
          showLimit(true);
          return [];
        }
        return tr;
      }),
      cm.EditorView.updateListener.of(update => {
        if (update.docChanged || locked) showLimit(false);
        if (syntax.get(update.startState) !== syntax.get(update.state)) showFormat(format, syntax.get(update.state));
        if (update.docChanged) changed();
        if (update.selectionSet || update.docChanged) position(update.state);
      })
    ] });
    original = state.doc;
    // The verified SFTP length already includes its original BOM and newlines.
    // Seed the first edit without flattening and re-encoding the entire buffer.
    if (!readOnly && Number.isSafeInteger(data.bytes))
      byteCounts.set(original, data.bytes - (bom ? 3 : 0) - (crlf ? original.lines - 1 : 0));
    dirty = locked = false;
    if (view) view.setState(state);
    else view = new cm.EditorView({ state, parent: document.querySelector('main') });
    position(state);
    if (data.focus) view.focus();
    post('loaded');
  }
  const find = () => cm.openSearchPanel(view);
  document.addEventListener('keydown', e => {
    if (!view) return;
    const tab = ['NextTab','PreviousTab','NewSerialTab','ReopenSerialTab'].find(action => matches(action, e));
    const save = matches('SftpSave', e);
    const jump = matches('GoTo', e);
    if (save || tab || jump || matches('SearchFocus', e)) {
      e.preventDefault();
      e.stopPropagation();
      if (e.repeat) return;
      if (tab) post('shortcut', { action: tab });
      else if (save) { if (!readOnly && !locked && dirty) post('save'); }
      else if (jump) askLine();
      else find();
    } else if (matches('SearchCancel', e) && cm.closeSearchPanel(view)) {
      e.preventDefault();
      view.focus();
    } else if (matches('SearchNext', e) || matches('SearchPrevious', e)) {
      e.preventDefault();
      (matches('SearchPrevious', e) ? cm.findPrevious : cm.findNext)(view);
    }
  }, true);
  const setLock = value => {
    locked = value;
    view.dispatch({ effects: lock.reconfigure(cm.EditorState.readOnly.of(readOnly || value)) });
  };
  host.addEventListener('message', ({data}) => {
    if (data.type === 'theme') document.documentElement.classList.toggle('light', data.light);
    else if (data.type === 'load') load(data);
    else if (data.type === 'find') find();
    else if (data.type === 'goToLine' && view && !locked && Number.isInteger(data.line) &&
             data.line >= 1 && data.line <= view.state.doc.lines) {
      const anchor = view.state.doc.line(data.line).from;
      view.dispatch({ selection: { anchor }, scrollIntoView: true });
      view.focus();
    }
    else if (data.type === 'focus') view?.focus();
    else if (data.type === 'finish') {
      if (data.saved) {
        original = view.state.doc;
        // Do not merge typing on either side of Ctrl+S into one undo step.
        view.dispatch({ annotations: cm.isolateHistory.of('full') });
      }
      setLock(false);
      changed();
    }
  });
  post('ready');
  return {
    lines() { return [view.state.doc.lineAt(view.state.selection.main.head).number, view.state.doc.lines]; },
    snapshot() { setLock(true); return view.state.doc.toString(); },
    dirty() { return dirty; }
  };
})();

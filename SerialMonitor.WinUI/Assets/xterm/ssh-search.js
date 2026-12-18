'use strict';

// Search the live xterm buffer only. Neither the query nor a second copy of
// the terminal history needs to cross the WebView boundary.
function sshSearch(term) {
  const bar = document.getElementById('find');
  const query = document.getElementById('query');
  const count = document.getElementById('count');
  const match = document.getElementById('matchCase');
  const addon = new SearchAddon.SearchAddon({ highlightLimit: 500 });
  term.loadAddon(addon);
  const lifecycle = new AbortController();
  const listen = (el, name, action) => el.addEventListener(name, action, { signal: lifecycle.signal });
  const decorations = { matchBackground: '#785200', matchBorder: '#edb740',
    activeMatchBackground: '#2664a4', activeMatchBorder: '#85c2ff' };
  addon.onDidChangeResults(({ resultIndex, resultCount }) => {
    count.textContent = !query.value ? '' : resultIndex < 0 && resultCount > 0 ? String(resultCount) :
      String(resultIndex + 1) + '/' + resultCount;
  });
  function find(reverse = false, incremental = false) {
    if (!query.value) {
      addon.clearDecorations();
      term.clearSelection();
      count.textContent = '';
      return;
    }
    const options = { incremental, caseSensitive: match.getAttribute('aria-pressed') === 'true', decorations };
    const found = reverse ? addon.findPrevious(query.value, options) : addon.findNext(query.value, options);
    if (!found) count.textContent = '0/0';
    query.focus();
  }
  function close() {
    bar.hidden = true;
    addon.clearDecorations();
    term.clearSelection();
    term.focus();
  }
  function open() {
    const selected = term.getSelection();
    if (selected && selected.length <= 256 && !/[\r\n]/.test(selected)) query.value = selected;
    bar.hidden = false;
    query.focus();
    query.select();
    if (query.value) find(false, true);
  }
  listen(query, 'input', e => { if (!e.isComposing) find(false, true); });
  listen(query, 'compositionend', () => find(false, true));
  listen(bar, 'keydown', e => {
    if (e.isComposing) return;
    const matches = action => serialMonitorShortcuts.matches(action, e);
    if (matches('SearchCancel')) close();
    else if (matches('SearchPrevious') || (e.target === query && matches('SearchSubmitPrevious'))) find(true);
    else if (matches('SearchNext') || (e.target === query && matches('SearchSubmitNext'))) find();
    else return;
    e.preventDefault();
  });
  listen(match, 'click', () => {
    addon.clearDecorations();
    term.clearSelection();
    match.setAttribute('aria-pressed', String(match.getAttribute('aria-pressed') !== 'true'));
    find(false, true);
  });
  listen(document.getElementById('next'), 'click', () => find());
  listen(document.getElementById('previous'), 'click', () => find(true));
  listen(document.getElementById('close'), 'click', close);

  // Decorate cells after parsing, preserving ANSI sequences, column widths
  // and the exact bytes seen by the shell. Bound work to visible rows.
  let timer, pattern, colors;
  const marks = new Map();
  function clear() {
    for (const { marker } of marks.values()) marker.dispose();
    marks.clear();
  }
  function paint() {
    timer = null;
    const buffer = term.buffer.active;
    if (!pattern || buffer.type !== 'normal') return clear();
    const keep = new Set();
    const end = Math.min(buffer.length, buffer.viewportY + term.rows);
    for (let y = buffer.viewportY; y < end && keep.size < 256; y++) {
      const line = buffer.getLine(y);
      const text = line.translateToString(true);
      let offset = 0, col = 0;
      function column(index) {
        while (offset < index && col < line.length) {
          const cell = line.getCell(col);
          offset += cell.getChars().length || 1;
          col += Math.max(1, cell.getWidth());
        }
        return col;
      }
      for (const hit of text.matchAll(pattern)) {
        const x = column(hit.index);
        const width = column(hit.index + hit[0].length) - x;
        if (width <= 0) continue;
        const color = colors.get(hit[0].toUpperCase());
        const id = [y, x, width, color].join('/');
        keep.add(id);
        const existing = marks.get(id);
        if (existing && existing.marker.line === y) continue;
        existing?.marker.dispose();
        const marker = term.registerMarker(y - buffer.baseY - buffer.cursorY);
        if (marker) {
          term.registerDecoration({ marker, x, width, foregroundColor: color });
          marks.set(id, { marker });
        }
        if (keep.size >= 256) break;
      }
    }
    for (const [id, { marker }] of marks) {
      if (!keep.has(id)) { marker.dispose(); marks.delete(id); }
    }
  }
  function schedule() {
    if (pattern && !timer) timer = setTimeout(paint, 80);
  }
  term.onWriteParsed(schedule);
  term.onScroll(schedule);
  term.onResize(schedule);
  function configure(options) {
    bar.classList.toggle('light', options.light);
    query.placeholder = options.findText || 'Find';
    query.setAttribute('aria-label', query.placeholder);
    for (const id of ['matchCase', 'next', 'previous', 'close']) {
      const button = document.getElementById(id);
      button.title = options[id] || id;
      button.setAttribute('aria-label', button.title);
    }
    clear();
    colors = new Map();
    const palette = options.light ? ['#b81d24', '#9a4a00', '#107332', '#005eaf'] :
      ['#ff7278', '#ffbc59', '#60dc91', '#69baff'];
    (options.keywords || []).forEach((group, i) => {
      for (const word of group.split(',').map(s => s.trim()).filter(Boolean))
        colors.set(word.toUpperCase(), palette[i]);
    });
    const words = [...colors.keys()].sort((a, b) => b.length - a.length)
      .map(word => {
        const literal = word.replace(/[.*+?^$()|[\]{}\\]/g, '\\$&');
        return (/^\w/.test(word) ? '\\b' : '') + literal + (/\w$/.test(word) ? '\\b' : '');
      });
    pattern = words.length ? new RegExp(words.join('|'), 'gi') : null;
    schedule();
  }
  const editing = () => !bar.hidden && bar.contains(document.activeElement);
  return { open, configure, editing, dispose(keepInput) {
    lifecycle.abort();
    clearTimeout(timer);
    clear();
    count.textContent = '';
    if (!keepInput) {
      bar.hidden = true;
      query.value = '';
    }
  } };
}

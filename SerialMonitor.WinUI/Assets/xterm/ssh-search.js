'use strict';

// Search the live xterm buffer only. Neither the query nor a second copy of
// the terminal history needs to cross the WebView boundary.
function sshSearch(term) {
  const bar = document.getElementById('find');
  const query = document.getElementById('query');
  const count = document.getElementById('count');
  const match = document.getElementById('matchCase');
  const highlightLimit = 500;
  const addon = new SearchAddon.SearchAddon({ highlightLimit });
  term.loadAddon(addon);
  const lifecycle = new AbortController();
  const listen = (el, name, action) => el.addEventListener(name, action, { signal: lifecycle.signal });
  let decorations;
  const searchOptions = incremental => ({
    incremental, caseSensitive: match.getAttribute('aria-pressed') === 'true', decorations
  });
  // xterm reports only decorated hits. Beyond that limit, keep one running
  // count per logical line, never a second history or a marker for every hit.
  let totals;
  const invalidate = () => { totals = undefined; };
  term.onWriteParsed(invalidate);
  term.onResize(invalidate);
  // Leave the search box in its usual corner unless it covers the active hit.
  function coversHit(selection) {
    if (!selection) return false;
    const { start, end } = selection;
    const row = start.y - term.buffer.active.viewportY;
    const screen = term.element.querySelector('.xterm-screen')?.getBoundingClientRect();
    if (!screen || row < 0 || row >= term.rows) return false;
    const box = bar.getBoundingClientRect();
    const right = start.y === end.y ? screen.left + end.x * screen.width / term.cols : screen.right;
    const top = screen.top + row * screen.height / term.rows;
    const bottom = screen.top + (end.y - term.buffer.active.viewportY + 1) * screen.height / term.rows;
    const edge = Math.min(box.top, window.innerHeight - box.bottom) + box.height;
    return right > box.left && top < edge && bottom < window.innerHeight - edge;
  }
  addon.onDidChangeResults(({ resultIndex, resultCount }) => {
    const selection = term.getSelectionPosition();
    // After a resize xterm can select the new cell before its decorations
    // reflow. Keep the position visible while it refreshes the old index.
    if (query.value && (resultCount === highlightLimit || (selection && resultIndex < 0))) {
      const buffer = term.buffer.active;
      const sensitive = match.getAttribute('aria-pressed') === 'true';
      if (!totals || totals.query !== query.value || totals.sensitive !== sensitive || totals.buffer !== buffer)
        totals = sshMatchCounts(buffer, query.value, sensitive);
      resultCount = totals.count;
      if (resultIndex < 0) resultIndex = totals.indexOf(selection?.start);
    } else invalidate();
    count.textContent = !query.value ? '' : resultIndex < 0 && resultCount > 0 ? String(resultCount) :
      String(resultIndex + 1) + '/' + resultCount;
    bar.classList.toggle('below', resultCount > 0 && coversHit(selection));
  });
  function clearResults() {
    bar.classList.remove('below');
    invalidate();
    addon.clearDecorations();
    term.clearSelection();
    count.textContent = '';
  }
  function find(reverse = false, incremental = false) {
    if (!query.value) return clearResults();
    const options = searchOptions(incremental);
    const found = reverse ? addon.findPrevious(query.value, options) : addon.findNext(query.value, options);
    if (!found) count.textContent = '0/0';
    query.focus();
  }
  function close() {
    clearResults();
    bar.hidden = true;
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
    clearResults();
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
    const themeChanged = bar.classList.contains('light') !== !!options.light;
    bar.classList.toggle('light', !!options.light);
    decorations = options.light
      ? { matchBackground: '#f9e5b9', activeMatchBackground: '#b4d8fa' }
      : { matchBackground: '#584322', activeMatchBackground: '#234f7c' };
    if (themeChanged && !bar.hidden && query.value) {
      // Repaint from the current selection without advancing or taking focus.
      addon.clearDecorations();
      addon.findNext(query.value, searchOptions(true), { noScroll: true });
    }
    bar.style.setProperty('--field-accent', options.findAccent || '');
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
  function reset(keepInput = false) {
    count.textContent = '';
    bar.classList.remove('below');
    if (!keepInput) {
      bar.hidden = true;
      query.value = '';
    }
  }
  return { open, close, configure, editing, reset, dispose(keepInput) {
    lifecycle.abort();
    clearTimeout(timer);
    clear();
    reset(keepInput);
  } };
}

function sshMatchCounts(buffer, query, sensitive) {
  const fold = text => sensitive ? text : text.toLowerCase();
  const needle = fold(query);
  const before = new Uint32Array(buffer.length);
  let count = 0;

  // Search soft-wrapped rows as one line, just like xterm. A wide glyph
  // wrapped at the right edge may leave an empty padding cell behind.
  function scan(row, stop) {
    let text = '', offset = Infinity;
    do {
      const line = buffer.getLine(row);
      const next = buffer.getLine(row + 1);
      if (row === stop?.y) offset = text.length + line.translateToString(false, 0, stop.x).length;
      let part = line.translateToString(!next?.isWrapped);
      if (next?.isWrapped && next.getCell(0)?.getWidth() === 2) {
        const last = line.getCell(line.length - 1);
        if (last?.getCode() === 0 && last.getWidth() === 1) part = part.slice(0, -1);
      }
      text += part;
      row++;
    } while (buffer.getLine(row)?.isWrapped);
    const haystack = fold(text);
    let hits = 0;
    for (let i = haystack.indexOf(needle); i >= 0; i = haystack.indexOf(needle, i + 1)) {
      if (i >= offset) break;
      hits++;
    }
    return { row, hits };
  }

  for (let row = 0; row < buffer.length;) {
    before[row] = count;
    const line = scan(row);
    count += line.hits;
    row = line.row;
  }
  function indexOf(start) {
    if (!start || start.y >= buffer.length) return -1;
    let row = start.y;
    while (row > 0 && buffer.getLine(row).isWrapped) row--;
    return before[row] + scan(row, start).hits;
  }
  return { buffer, query, sensitive, count, indexOf };
}

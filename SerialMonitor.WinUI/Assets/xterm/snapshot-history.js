/* Fast path for complete records produced by LogViewModel.Xterm.
 * The current screen, partial records and unsupported input stay with xterm.
 */
(function (root) {
  'use strict';

  function encodeStyledRow(text, cols, cells, palette) {
    // Only accept the app's self-contained color spans and fixed-width
    // Hangul syllables. Tabs, combining marks and wrapping need the parser.
    let color = null, column = 0;
    cells.fill(0);
    for (let i = 0; i < text.length; i++) {
      const code = text.charCodeAt(i);
      if (code === 27) {
        if (text[i + 1] !== '[') return null;
        const end = text.indexOf('m', i + 2);
        if (end < 0 || end - i > 96) return null;
        const sgr = text.slice(i + 2, end);
        if (sgr === '0') color = null;
        else {
          if (!/^\d{1,3}(?:;\d{1,3}){0,9}$/.test(sgr)) return null;
          // Only cache spans starting from default colors. A new foreground
          // inside an existing span inherits that span's background.
          const previous = color;
          color = previous ? root.SerialMonitorLineHighlighting.colors(sgr, previous)
            : palette.get(sgr) ?? root.SerialMonitorLineHighlighting.colors(sgr);
          if (!color) return null;
          if (!previous) palette.set(sgr, color);
        }
        i = end;
        continue;
      }
      const width = code >= 32 && code <= 126 ? 1 : code >= 0xac00 && code <= 0xd7a3 ? 2 : 0;
      if (!width || column + width > cols) return null;
      cells[column * 3] = (width << 22) | code;
      for (let n = 0; n < width; n++, column++) {
        cells[column * 3 + 1] = color?.foreground ?? 0;
        cells[column * 3 + 2] = color?.background ?? 0;
      }
    }
    if (color) return null;
    for (; column < cols; column++) cells[column * 3] = 0x400000;
    return root.SerialMonitorCompactScrollback.pack(cells);
  }

  function appendPrefix(terminal, storage, chunk, record, afterReset = false) {
    const buffer = terminal.buffer.active;
    const cols = terminal.cols;
    const available = terminal.options.scrollback - buffer.baseY;
    if (available <= 0 || cols < 1 || cols > 65535 || buffer.cursorX !== 0 ||
        buffer.cursorY !== (afterReset ? 0 : terminal.rows - 1) || buffer.baseY !== buffer.viewportY) return chunk;
    // Leave at least one screen of line feeds in the native parser. Even a
    // partial final line and its continuation must retain native cursor state.
    let limit = chunk.length;
    for (let i = 0; i < terminal.rows; i++) {
      limit = chunk.lastIndexOf('\n', limit - 1);
      if (limit <= 0) return chunk;
    }
    const pattern = /\x1b\]777;(\d+),(-?\d+)\x07([^\r\n]*)\r\n/y;
    const rows = [], palette = new Map(), cells = new Uint32Array(cols * 3);
    let end = 0;
    while (end < limit && rows.length < available) {
      const match = pattern.exec(chunk);
      if (!match || pattern.lastIndex > limit) break;
      const timestamp = Number(match[2]);
      if (!Number.isSafeInteger(timestamp)) break;
      const text = match[3];
      if (!/[^\x20-\x7e]/.test(text)) {
        const count = Math.max(1, Math.ceil(text.length / cols));
        if (rows.length + count > available) break;
        // A full final column wraps only when another character follows.
        for (let i = 0; i < count; i++) {
          const packed = root.SerialMonitorCompactScrollback.packAscii(text.slice(i * cols, (i + 1) * cols), cols);
          rows.push({ id: match[1], timestamp, packed, wrapped: i !== 0 });
        }
      } else {
        const packed = encodeStyledRow(text, cols, cells, palette);
        if (!packed) break;
        rows.push({ id: match[1], timestamp, packed, wrapped: false });
      }
      end = pattern.lastIndex;
    }
    if (!rows.length || !storage.appendHistory(rows, afterReset)) return chunk;
    record(rows);
    return chunk.slice(end);
  }

  root.SerialMonitorSnapshotHistory = { appendPrefix };
})(globalThis);

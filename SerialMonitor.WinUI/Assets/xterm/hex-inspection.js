// The host validates the selected text against the current tab's visible log.
// Convert only that bounded window, without touching xterm's data or selection.
(function (root) {
  'use strict';

  function inspectHex(bytes) {
    const length = bytes.length;
    if (length < 1 || length > 8) return null;
    const view = length === 4 || length === 8
      ? new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength) : null;
    const hex = [], binary = [];
    let ascii = '', le = 0n, be = 0n;
    for (let i = 0; i < length; i++) {
      const byte = bytes[i];
      hex.push(byte.toString(16).toUpperCase().padStart(2, '0'));
      if (length <= 2) binary.push(byte.toString(2).padStart(8, '0'));
      ascii += byte === 32 ? '␠' : byte > 32 && byte < 127 ? String.fromCharCode(byte) : '·';
      be = (be << 8n) | BigInt(byte);
      le = (le << 8n) | BigInt(bytes[length - i - 1]);
    }

    function value(order, unsigned) {
      let float = null;
      if (view) {
        const little = order === 'LE';
        const number = length === 4 ? view.getFloat32(0, little) : view.getFloat64(0, little);
        float = Object.is(number, -0) ? '-0' : String(number);
      }
      return { order, unsigned: String(unsigned), signed: String(BigInt.asIntN(8 * length, unsigned)), float };
    }

    return {
      hex: hex.join(' '), ascii, binary: length <= 2 ? binary.join(' ') : null,
      values: length === 1 ? [value('', be)] : [value('LE', le), value('BE', be)]
    };
  }

  function candidate(terminal, rows, position, selected) {
    if (!position || selected.length < 2 || selected.length > 25 ||
        terminal._core?._selectionService?._activeSelectionMode === 3) return null;
    const match = /^ ?([0-9a-f]{2}(?: [0-9a-f]{2}){0,7}) ?$/i.exec(selected);
    if (!match) return null;
    const { start, end } = position;
    // One cell per ASCII character. Reject trimmed padding and hard line
    // breaks. This also bounds the wrap check to the small selected range.
    if ((end.y - start.y) * terminal.cols + end.x - start.x !== selected.length) return null;
    const anchor = rows.anchorAtRow(start.y);
    if (!anchor || anchor.id.length > 19 || rows.anchorAtRow(end.y)?.id !== anchor.id) return null;
    for (let row = start.y + 1; row <= end.y; row++)
      if (!terminal.buffer.active.getLine(row)?.isWrapped) return null;
    const offset = (start.y - anchor.firstRow) * terminal.cols + start.x + (selected[0] === ' ' ? 1 : 0);
    return { lineId: anchor.id, start: offset, text: match[1] };
  }

  function render(hint, text, maxWidth, maxHeight) {
    const bytes = Uint8Array.from(text.split(' '), token => parseInt(token, 16));
    const { hex, ascii, binary, values } = inspectHex(bytes);
    const bits = bytes.length * 8;
    const unsignedWidth = Math.max(...values.map(value => value.unsigned.length)) + 2;
    const header = hint.textContent;
    hint.classList.add('inspected');
    function fits(split, showBinary, showAscii) {
      const lines = [header, 'HEX   ' + hex + (showAscii ? (split ? '\n' : '      ') + 'ASCII  ' + ascii : '')];
      if (showBinary && binary) lines.push('BIN   ' + binary);
      for (const { order, unsigned, signed, float } of values) {
        const label = order ? order + '    ' : '';
        const indent = order ? '      ' : '';
        const first = split ? unsigned + '\n' + indent : unsigned.padEnd(unsignedWidth);
        lines.push(label + 'U' + bits + ' ' + first + 'I' + bits + ' ' + signed);
        if (float !== null) lines.push(indent + 'Float' + bits + ' ' + float);
      }
      hint.textContent = lines.join('\n');
      return hint.offsetWidth <= maxWidth && hint.offsetHeight <= maxHeight;
    }

    // Measure only after host approval, never while dragging or receiving RX.
    if (fits(false, true, true)) return;
    const split = hint.offsetWidth > maxWidth;
    if (split && fits(true, true, true)) return;
    if (binary && fits(split, false, true)) return;
    if (fits(split, false, false)) return;
    hint.classList.remove('inspected');
    hint.textContent = header;
  }

  root.SerialMonitorHexInspection = { inspectHex, candidate, render };
  if (typeof module === 'object') module.exports = root.SerialMonitorHexInspection;
})(globalThis);

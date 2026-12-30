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

  function readout(text) {
    const bytes = Uint8Array.from(text.split(' '), token => parseInt(token, 16));
    const { ascii, binary, values } = inspectHex(bytes);
    if (values.length === 2 && values[0].unsigned === values[1].unsigned) {
      values.length = 1;
      values[0].order = 'LE/BE';
    }
    return { length: bytes.length, ascii: /[^·]/.test(ascii) ? ascii : '', binary, values };
  }

  function part(className, text) {
    const node = document.createElement('span');
    node.className = className;
    node.textContent = text;
    return node;
  }

  function layout(count) {
    const content = document.createElement('div');
    content.className = 'hex-readout';
    const size = part('hex-count', count);
    const fields = document.createElement('div');
    fields.className = 'hex-fields';
    content.append(size, fields);
    return { content, size, fields };
  }

  // One elapsed-time row per terminal. Reuse the nodes throughout the drag
  // and when the final, asynchronously counted byte total arrives.
  let timing;
  function renderTiming(hint, count, elapsed) {
    if (!timing) {
      timing = layout('');
      timing.content.classList.add('hex-timing');
      timing.value = document.createTextNode('');
      timing.fields.append(part('hex-label', 'Δt '), timing.value);
    }
    if (timing.size.textContent !== count) timing.size.textContent = count;
    if (timing.value.data !== elapsed) timing.value.data = elapsed;
    // Hiding clears the class but may leave this same row attached.
    if (!hint.classList.contains('inspected')) hint.classList.add('inspected');
    if (hint.firstChild !== timing.content) hint.replaceChildren(timing.content);
  }

  function render(hint, data, maxWidth, maxHeight, details) {
    const { length, ascii, binary, values } = data;
    const count = length + ' B';
    const { content, fields } = layout(count);
    const width = Math.max(...values.map(value => value.unsigned.length));
    for (const { order, unsigned, signed, float } of values) {
      if (fields.childNodes.length) fields.append('\n');
      if (order) fields.append(part('hex-label', order + ' '));
      fields.append(unsigned.padStart(width));
      if (signed !== unsigned) fields.append(part('hex-secondary', ' (' + signed + ')'));
      if (length === 1) {
        fields.append(part('hex-secondary', '  ' + binary));
        if (ascii) fields.append(part('hex-label', "  '" + ascii + "'"));
      }
      if (details && float !== null)
        fields.append('\n', part('hex-label', 'F' + (length * 8) + ' '), float);
    }
    if (details && length > 1) {
      if (binary) fields.append('\n', part('hex-label', 'BIN  '), binary);
      if (ascii) fields.append('\n', part('hex-label', 'ASCII  '), ascii);
    }
    hint.classList.add('inspected');
    hint.replaceChildren(content);
    // Reduce padding before using more rows. Never truncate digits.
    if (hint.offsetWidth > maxWidth) {
      content.classList.add('tight');
      if (hint.offsetWidth > maxWidth) content.classList.add('stacked');
    }
    if (hint.offsetWidth <= maxWidth && hint.offsetHeight <= maxHeight) return;
    if (details) return render(hint, data, maxWidth, maxHeight, false);
    hint.classList.remove('inspected');
    hint.textContent = count;
  }

  root.SerialMonitorHexInspection = { inspectHex, candidate, readout, render, renderTiming };
  if (typeof module === 'object') module.exports = root.SerialMonitorHexInspection;
})(globalThis);

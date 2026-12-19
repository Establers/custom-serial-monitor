// Sliced reads of large selections in the bundled xterm normal buffer.
// Never change the terminal's selection or expand its cold-row cache to copy.
(function (root) {
  'use strict';

  const { asciiLength, unpack } = root.SerialMonitorCompactScrollback;
  const decoder = new TextDecoder();
  const newline = ['Windows', 'Win16', 'Win32', 'WinCE'].includes(navigator.platform) ? '\r\n' : '\n';
  // scheduler.yield() boosts the continuation above the timers that drain RX.
  // Re-enter on the timer queue so append, pointer and fit work can run too.
  const yieldToUI = () => new Promise(resolve => setTimeout(resolve, 0));

  function large(terminal, position) {
    if (!position) return false;
    const rows = position.end.y - position.start.y + 1;
    return rows > 2000 || rows * terminal.cols > 128 * 1024;
  }

  // Context menus must copy what the user selected when opening the menu.
  // Cold rows replace their packed bytes on mutation. Pin those immutable bytes,
  // and read the live screen before RX can recycle it.
  function capture(terminal, position) {
    const core = terminal._core;
    const buffer = core._bufferService.buffer;
    const { start, end } = position;
    const box = core._selectionService._activeSelectionMode === 3;
    if (box && start.x === end.x) return '';
    const left = box ? Math.min(start.x, end.x) : start.x;
    const right = box ? Math.max(start.x, end.x) : end.x;
    const length = end.y - start.y + 1;
    const rows = new Array(length);
    const wrapped = new Uint8Array(length);
    for (let i = 0; i < length; i++) {
      const line = buffer.lines.get(start.y + i);
      wrapped[i] = !box && i > 0 && line?.isWrapped ? 1 : 0;
      if (line?._packedCells) {
        rows[i] = line._combinedCells
          ? { cells: line._packedCells, combined: { ...line._combinedCells } }
          : line._packedCells;
      } else {
        rows[i] = line?.translateToString(true, box || !i ? left : 0, box || i === length - 1 ? right : undefined) ?? '';
      }
    }
    return { length, rows, wrapped, box, left, right, scratch: buffer.getBlankLine() };
  }

  function textAt(snapshot, i) {
    const data = snapshot.rows[i];
    if (typeof data === 'string') return data;
    const start = snapshot.box || !i ? snapshot.left : 0;
    const end = snapshot.box || i === snapshot.length - 1 ? snapshot.right : undefined;
    const cells = data.cells ?? data;
    const used = asciiLength(cells);
    if (used >= 0) return decoder.decode(cells.subarray(3 + start, 3 + Math.min(used, end ?? used)));
    const line = snapshot.scratch;
    line._data = unpack(cells);
    line._combined = data.combined;
    line.length = line._data.length / 3;
    return line.translateToString(true, start, end);
  }

  // Process a logical line at a time. Yield between physical rows even for a
  // single large packet. Only an explicit text request joins the full result.
  async function read(snapshot, signal, countLine) {
    const text = countLine ? null : [];
    let count = 0;
    let pending = '';
    let index = 0;
    await yieldToUI();
    while (index < snapshot.length) {
      if (signal.aborted) return;
      // Start the timer before scanning so its minimum delay overlaps work.
      const next = yieldToUI();
      const deadline = performance.now() + 5;
      do {
        const row = textAt(snapshot, index);
        pending += row;
        index++;
        if (!snapshot.wrapped[index]) {
          const line = pending.replace(/\u00a0/g, ' ');
          if (countLine) count += countLine(line);
          else text.push(line);
          pending = '';
        }
      } while (index < snapshot.length && (index % 32 || performance.now() < deadline));
      if (index < snapshot.length) await next;
    }
    return countLine ? count : text.join(newline);
  }

  root.SerialMonitorHexSelection = { capture, large, read };
})(globalThis);

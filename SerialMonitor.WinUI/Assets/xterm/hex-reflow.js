/* Width changes for large, append-only HEX logs. Prepare complete records
 * off the live row list. RX keeps using the old geometry until commit. */
(function (root) {
  'use strict';

  const sliceMs = 4;
  const batchRows = 128;

  function create(terminal, storage, { dimensions, retry, onError }) {
    let job = null;
    let disposed = false;

    function cancel() {
      if (!job) return false;
      clearTimeout(job.timer);
      job.trim.dispose();
      job = null;
      return true;
    }

    // Reuse the shipped parser's buffer implementation for styled, wrapped
    // or Unicode records and the live cursor. No writes to the source cells.
    function resizeBlock(state, first, end, live, emit) {
      const { buffer, lines, cols, oldCols } = state;
      const rows = live ? terminal.rows : 2;
      const service = { cols: oldCols, rows };
      const count = end - first;
      const scrollback = count * (1 + Math.ceil(oldCols / (cols - 1)));
      const options = { rawOptions: { ...buffer._optionsService.rawOptions, scrollback } };
      const block = new buffer.constructor(true, options, service);
      for (let i = first; i < end; i++) block.lines.push(lines.get(i).clone());
      if (!live) {
        // Keep the cursor on a separate line so even the last record wraps.
        block.lines.push(block.getBlankLine());
        block.lines.push(block.getBlankLine());
      }
      block.ybase = block.ydisp = block.lines.length - rows;
      block.y = live ? buffer.y : rows - 1;
      block.x = live ? buffer.x : 0;
      service.cols = cols;
      block.resize(cols, rows);
      block._memoryCleanupQueue.clear();
      const limit = block.lines.length - (live ? 0 : rows);
      for (let i = 0; i < limit; i++) {
        const row = block.lines.get(i);
        emit(live ? row : storage.archive(row));
      }
    }

    function put(state, line) {
      state.output[state.written++ % state.capacity] = line;
    }

    function commit(state, first) {
      const { buffer, lines, cols, capacity, output, dropped, offsets } = state;
      const size = dimensions();
      if (!size || size.cols !== cols || size.rows !== state.rows) return false;
      // RX can evict part of a wrapped record between slices. Rebuild just
      // the surviving first record against its new start in the source ring.
      let skip = offsets[dropped % capacity];
      if (skip < 0) {
        const remaining = -skip;
        const head = [];
        resizeBlock(state, 0, remaining, false, row => head.push(row));
        skip = offsets[(dropped + remaining) % capacity] - head.length;
        for (let i = 0; i < head.length; i++) {
          const index = skip + i;
          if (index >= state.written - capacity) output[(index + capacity) % capacity] = head[i];
        }
      }
      resizeBlock(state, first, lines.length, true, state.emit);
      const total = state.written - skip;
      const length = Math.min(capacity, total);
      const removed = total - length;
      const following = buffer.ydisp === buffer.ybase;
      const delta = total - lines.length;
      // Release references evicted by live RX while the plan was in flight.
      for (let i = Math.max(0, state.written - capacity); i < skip; i++) output[i % capacity] = undefined;

      // Preserve the CircularList object and its subscriptions. The normal
      // buffer already has the new width; xterm still updates the renderer,
      // row count, tab stops, alternate buffer and resize subscribers.
      lines._array = output;
      lines._startIndex = (state.written - length) % capacity;
      lines._length = length;
      buffer.ybase = length - terminal.rows;
      buffer.ydisp = following ? buffer.ybase : Math.min(buffer.ydisp, buffer.ybase);
      buffer.savedY = Math.max(0, Math.min(buffer.savedY + delta, length - 1));
      buffer._cols = cols;
      cancel();
      if (removed) lines.onTrimEmitter.fire(removed);
      terminal.resize(cols, size.rows);
      return true;
    }

    function step(state) {
      if (job !== state) return;
      const { buffer, lines, capacity, offsets } = state;
      try {
        if (state.invalid || terminal._core._bufferService.buffer !== buffer ||
            buffer.lines !== lines || terminal.cols !== state.oldCols ||
            lines.maxLength !== capacity || buffer.markers.length ||
            state.dropped > state.read || buffer.y !== terminal.rows - 1) {
          cancel();
          retry();
          return;
        }
        const deadline = performance.now() + sliceMs;
        do {
          const first = state.read - state.dropped;
          offsets[state.read % capacity] = state.written;
          let end = first + 1;
          while (end < buffer.ybase && lines.get(end).isWrapped) end++;
          if (first >= buffer.ybase - batchRows || end >= buffer.ybase) {
            if (!commit(state, first)) { cancel(); retry(); }
            return;
          }
          if (!storage.wrapAscii(lines, first, end, state.oldCols, state.cols, state.emit))
            resizeBlock(state, first, end, false, state.emit);
          const next = end + state.dropped;
          // Negative entries count the source rows left in a soft wrap.
          while (++state.read < next) offsets[state.read % capacity] = state.read - next;
        } while (performance.now() < deadline);
        state.timer = setTimeout(() => step(state), 0);
      } catch (error) {
        cancel();
        onError(error);
      }
    }

    function request() {
      const buffer = terminal._core._bufferService.buffers.normal;
      const lines = buffer.lines;
      const size = dimensions();
      if (disposed || !size || !Number.isSafeInteger(size.cols) || !Number.isSafeInteger(size.rows) ||
          size.rows < 1 || size.cols === terminal.cols || size.cols < 2 || size.cols > 65535 ||
          buffer.ybase < 4096 || buffer.y !== terminal.rows - 1 || buffer.markers.length ||
          terminal._core._bufferService.buffer !== buffer || !buffer._isReflowEnabled ||
          !Array.isArray(lines._array) || lines._array.length !== lines.maxLength ||
          lines._length !== lines.length || buffer._cols !== terminal.cols ||
          !storage.wrapAscii) return false;
      if (job && job.cols === size.cols && job.lines === lines && job.rows === size.rows) return true;
      cancel();
      // Native xterm adjusts viewport height (and its exact retention limit)
      // before rewrapping. Keep the same order for simultaneous changes.
      if (size.rows !== terminal.rows)
        storage.withRowCapacity(size.rows, () => terminal.resize(terminal.cols, size.rows));
      const capacity = lines.maxLength;
      const state = {
        buffer, lines, capacity, cols: size.cols, rows: size.rows, oldCols: terminal.cols,
        read: 0, written: 0, dropped: 0, invalid: false,
        output: new Array(capacity), offsets: new Int32Array(capacity)
      };
      state.emit = row => put(state, row);
      state.trim = lines.onTrim(count => { state.dropped += count; });
      job = state;
      step(state);
      return true;
    }

    return {
      request, cancel,
      changed(row) { if (job && row < job.read - job.dropped) job.invalid = true; },
      dispose() { disposed = true; cancel(); }
    };
  }

  root.SerialMonitorHexReflow = { create };
  if (typeof module === 'object') module.exports = { create };
})(globalThis);

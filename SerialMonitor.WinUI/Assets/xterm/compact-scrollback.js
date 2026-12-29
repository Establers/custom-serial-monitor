/* Lossless cold-row storage for the bundled xterm BufferLine layout.
 * Only historical rows are replaced; the parser's live screen stays native.
 * Keep the differential tests against xterm.js when updating that dependency.
 */
(function (root) {
  'use strict';

  // Encode the three uint32 cell planes independently. XOR deltas make ASCII
  // content small; runs compact repeated colors and trailing empty cells.
  function pack(data) {
    const bytes = [];
    function uint(value) {
      value >>>= 0;
      while (value >= 128) {
        bytes.push((value & 127) | 128);
        value >>>= 7;
      }
      bytes.push(value);
    }
    uint(data.length);
    for (let plane = 0; plane < 3; plane++) {
      let previous = 0;
      for (let i = plane; i < data.length;) {
        let end = i + 3;
        while (end < data.length && data[end] === data[i]) end += 3;
        const count = (end - i) / 3;
        if (count >= 3) {
          uint(count * 2 + 1);
          uint(data[i] ^ previous);
          previous = data[i];
          i = end;
        } else {
          end = i;
          do {
            end += 3;
          } while (end < data.length && !(end + 6 < data.length &&
            data[end] === data[end + 3] && data[end] === data[end + 6]));
          uint(((end - i) / 3) * 2);
          for (; i < end; i += 3) {
            uint(data[i] ^ previous);
            previous = data[i];
          }
        }
      }
    }
    // High-entropy cells must never expand beyond their original byte size
    // (apart from a one-byte encoding tag).
    if (bytes.length >= data.byteLength) {
      const result = new Uint8Array(data.byteLength + 1);
      result[0] = 0;
      result.set(new Uint8Array(data.buffer, data.byteOffset, data.byteLength), 1);
      return result;
    }
    const result = new Uint8Array(bytes.length + 1);
    result[0] = 1;
    result.set(bytes, 1);
    return result;
  }

  // Printable ASCII with default attributes. Do not retain slices of a large
  // transport chunk or allocate the three full cell planes just to pack them.
  function packAscii(text, cols) {
    const bytes = new Uint8Array(text.length + 3);
    bytes[0] = 2;
    bytes[1] = cols;
    bytes[2] = cols >>> 8;
    for (let i = 0; i < text.length; i++) bytes[i + 3] = text.charCodeAt(i);
    return bytes;
  }

  // Tag 2 is the snapshot format. Tag 3 adds a single foreground/background
  // pair after the text for whole-row rule colors. Other layouts stay lossless
  // in the general codec, including internal blanks and extended attributes.
  function asciiLength(bytes) {
    return bytes?.[0] === 2 ? bytes.length - 3 : bytes?.[0] === 3 ? bytes.length - 11 : -1;
  }

  // Tag 3 stores its uniform colors as two big-endian uint32 values.
  function colorAt(bytes, offset) {
    return ((bytes[offset] << 24) | (bytes[offset + 1] << 16) |
      (bytes[offset + 2] << 8) | bytes[offset + 3]) >>> 0;
  }

  function packRow(data) {
    const width = data.length / 3;
    const fg = data[1], bg = data[2];
    if (width > 65535 || bg & 0x10000000) return pack(data);
    let used = 0;
    while (used < width) {
      const i = 3 * used;
      if (data[i] < 0x400020 || data[i] > 0x40007e || data[i + 1] !== fg || data[i + 2] !== bg) break;
      used++;
    }
    for (let i = used * 3; i < data.length; i += 3)
      if (data[i] !== 0x400000 || data[i + 1] || data[i + 2]) return pack(data);
    const bytes = new Uint8Array(used + (fg || bg ? 11 : 3));
    bytes[0] = fg || bg ? 3 : 2;
    bytes[1] = width;
    bytes[2] = width >>> 8;
    for (let i = 0; i < used; i++) bytes[i + 3] = data[i * 3];
    if (fg || bg) {
      const colors = new DataView(bytes.buffer, used + 3);
      colors.setUint32(0, fg);
      colors.setUint32(4, bg);
    }
    return bytes;
  }

  function unpack(bytes) {
    if (bytes[0] === 0) return new Uint32Array(bytes.slice(1).buffer);
    if (bytes[0] === 2 || bytes[0] === 3) {
      const width = bytes[1] | (bytes[2] << 8);
      const data = new Uint32Array(width * 3);
      const used = asciiLength(bytes);
      const colors = bytes[0] === 3 ? new DataView(bytes.buffer, bytes.byteOffset + used + 3) : null;
      const fg = colors?.getUint32(0) ?? 0, bg = colors?.getUint32(4) ?? 0;
      for (let i = 0; i < used; i++) {
        data[i * 3] = 0x400000 | bytes[i + 3];
        data[i * 3 + 1] = fg;
        data[i * 3 + 2] = bg;
      }
      for (let i = used; i < width; i++) data[i * 3] = 0x400000;
      return data;
    }
    let offset = 1;
    function uint() {
      let result = 0, shift = 0, byte;
      do {
        byte = bytes[offset++];
        result |= (byte & 127) << shift;
        shift += 7;
      } while (byte & 128);
      return result >>> 0;
    }
    const data = new Uint32Array(uint());
    for (let plane = 0; plane < 3; plane++) {
      let previous = 0;
      for (let i = plane; i < data.length;) {
        const token = uint(), count = token >>> 1;
        if (token & 1) {
          const value = (uint() ^ previous) >>> 0;
          for (let n = 0; n < count; n++, i += 3) data[i] = value;
          previous = value;
        } else {
          for (let n = 0; n < count; n++, i += 3) {
            previous = (uint() ^ previous) >>> 0;
            data[i] = previous;
          }
        }
      }
    }
    return data;
  }

  function install(terminal, { hotRows = 256, cacheRows = 512, onError = console.error } = {}) {
    if (!Number.isInteger(hotRows) || hotRows < 0 || !Number.isInteger(cacheRows) || cacheRows < 2) {
      throw new Error('Invalid compact scrollback cache limits');
    }
    const buffers = terminal._core?._bufferService?.buffers;
    const sample = buffers?.normal?.lines?.get(0);
    if (!sample || !(sample._data instanceof Uint32Array) || sample._data.length !== sample.length * 3) {
      throw new Error('Unsupported xterm cell layout for compact scrollback');
    }
    const nativePrototype = Object.getPrototypeOf(sample);
    const cache = new Set();
    let disposed = false;
    let failed = false;
    let timer = null;
    let trackedLines = null;
    let scanned = 0;
    let subscriptions = [];

    function remember(line) {
      cache.add(line);
      if (cache.size > cacheRows) {
        const oldest = cache.values().next().value;
        // _data is mutable. Re-encode on eviction, never reuse an old encoding.
        oldest._packedCells = packRow(oldest._denseCells);
        oldest._denseCells = null;
        if (oldest._combinedCells && Object.keys(oldest._combinedCells).length === 0) oldest._combinedCells = null;
        if (oldest._extendedCells && Object.keys(oldest._extendedCells).length === 0) oldest._extendedCells = null;
        cache.delete(oldest);
      }
    }

    const decoder = new TextDecoder();
    const compactPrototype = Object.create(nativePrototype, {
      _combined: {
        get() { return this._combinedCells ??= {}; },
        set(value) { this._combinedCells = value; }
      },
      _extendedAttrs: {
        get() { return this._extendedCells ??= {}; },
        set(value) { this._extendedCells = value; }
      },
      _data: {
        get() {
          if (!this._denseCells) {
            this._denseCells = unpack(this._packedCells);
            this._packedCells = null;
            remember(this);
          }
          return this._denseCells;
        },
        set(value) {
          this._denseCells = value;
          this._packedCells = null;
          remember(this);
        }
      },
      getTrimmedLength: { value() {
        const length = asciiLength(this._packedCells);
        return length < 0 ? nativePrototype.getTrimmedLength.call(this) : length;
      } },
      // The DOM renderer calls these on every scroll. Both ASCII tags have
      // single-width cells and default, uncolored padding. Edits invalidate
      // _packedCells and immediately fall back to the native implementation.
      getNoBgTrimmedLength: { value() {
        const length = asciiLength(this._packedCells);
        return length < 0 ? nativePrototype.getNoBgTrimmedLength.call(this) : length;
      } },
      loadCell: { value(column, cell) {
        const bytes = this._packedCells;
        const length = asciiLength(bytes);
        if (length < 0 || column < 0 || column >= this.length)
          return nativePrototype.loadCell.call(this, column, cell);
        const used = column < length;
        const styled = used && bytes[0] === 3;
        cell.content = 0x400000 | (used ? bytes[3 + column] : 0);
        cell.fg = styled ? colorAt(bytes, 3 + length) : 0;
        cell.bg = styled ? colorAt(bytes, 7 + length) : 0;
        return cell;
      } },
      translateToString: { value(trim, start, end, columns) {
        const bytes = this._packedCells;
        const length = asciiLength(bytes);
        if (length < 0 || columns || !trim)
          return nativePrototype.translateToString.call(this, trim, start, end, columns);
        return decoder.decode(bytes.subarray(3 + (start ?? 0), 3 + Math.min(length, end ?? length)));
      } },
      resize: { value(cols, fillCell) {
        // A height-only resize must not inflate the entire history.
        if (cols === this.length && !this._denseCells) return false;
        return nativePrototype.resize.call(this, cols, fillCell);
      } },
      cleanupMemory: { value() {
        return this._denseCells ? nativePrototype.cleanupMemory.call(this) : 0;
      } }
    });

    function archivedRow(length, packed) {
      const result = Object.create(compactPrototype);
      result.isWrapped = false;
      result._combinedCells = null;
      result._extendedCells = null;
      result.length = length;
      result._denseCells = null;
      result._packedCells = packed;
      return result;
    }

    function archive(line) {
      const result = archivedRow(line.length, packRow(line._data));
      result.isWrapped = line.isWrapped;
      result._combinedCells = Object.keys(line._combined).length ? line._combined : null;
      result._extendedCells = Object.keys(line._extendedAttrs).length ? line._extendedAttrs : null;
      return result;
    }

    // Rewrap complete, uniformly styled single-width records without
    // expanding their cells. Keep spaces at every physical row boundary.
    function wrapAscii(lines, first, end, oldCols, cols, emit) {
      const initial = lines.get(first);
      if (initial.isWrapped || asciiLength(initial._packedCells) < 0) return false;
      const style = initial._packedCells[0] === 3 ? initial._packedCells.subarray(-8) : null;
      let length = 0;
      for (let i = first; i < end; i++) {
        const bytes = lines.get(i)._packedCells;
        const used = asciiLength(bytes);
        if (used < 0 || (i + 1 < end && used !== oldCols) || bytes[0] !== initial._packedCells[0]) return false;
        if (style && i > first) {
          for (let j = 0; j < 8; j++) if (bytes[3 + used + j] !== style[j]) return false;
        }
        length += used;
      }
      for (let start = 0; start < length || start === 0; start += cols) {
        const count = Math.min(cols, length - start);
        const packed = new Uint8Array(count + (style ? 11 : 3));
        packed[0] = style ? 3 : 2;
        packed[1] = cols;
        packed[2] = cols >>> 8;
        if (style) packed.set(style, 3 + count);
        for (let j = 0; j < count;) {
          const source = lines.get(first + Math.floor((start + j) / oldCols))._packedCells;
          const offset = (start + j) % oldCols;
          const take = Math.min(count - j, oldCols - offset);
          packed.set(source.subarray(3 + offset, 3 + offset + take), 3 + j);
          j += take;
        }
        const row = archivedRow(cols, packed);
        row.isWrapped = start > 0;
        emit(row);
      }
      return true;
    }

    // The pinned xterm CircularList copies every row reference when its
    // capacity changes. For a linear list with room for all live rows the
    // physical indices are identical. Leave wrapping and eviction to xterm.
    function withRowCapacity(rows, fit) {
      const normal = buffers.normal;
      const lines = normal.lines;
      const previousRows = terminal.rows;
      const capacity = lines.maxLength;
      const next = terminal.options.scrollback + rows;
      if (disposed || failed || terminal._core._bufferService.buffer !== normal ||
          !Number.isSafeInteger(rows) || rows < 1 || next > 0xffffffff ||
          capacity !== terminal.options.scrollback + previousRows || lines.length > next ||
          lines._startIndex !== 0 || lines._maxLength !== capacity ||
          !Array.isArray(lines._array) || lines._array.length !== capacity) {
        return fit();
      }

      lines._array.length = next;
      lines._maxLength = next;
      try {
        return fit();
      } finally {
        // A synchronous fit may fail or skip the resize if metrics disappear.
        if (terminal.rows === previousRows && lines.maxLength === next) lines.maxLength = capacity;
      }
    }

    // The caller leaves at least one screen for the parser, including its
    // normal scroll and paint events. Keep the native cursor rows intact.
    function appendHistory(rows, afterReset = false) {
      const { _bufferService: service, _inputHandler: input } = terminal._core;
      const buffer = buffers.normal;
      const lines = buffer.lines;
      const last = lines.length - 1;
      if (disposed || failed || !rows.length || service.buffer !== buffer || service.isUserScrolling ||
          input?._parser?.currentState !== 0 || input._curAttrData?.fg !== 0 || input._curAttrData?.bg !== 0 ||
          buffer.ydisp !== buffer.ybase || buffer.x !== 0 || buffer.scrollTop !== 0 ||
          buffer.scrollBottom !== terminal.rows - 1 || lines.length + rows.length > lines.maxLength) return false;
      const start = buffer.ybase + buffer.y;
      if (afterReset) {
        if (start !== 0 || lines.length !== terminal.rows || buffer.markers?.length) return false;
      } else if (start !== last || buffer.y !== terminal.rows - 1) return false;

      // On reset, xterm has a whole blank screen at row zero. Insert before it
      // so the parser still sees a clean viewport. Validate before mutation.
      const blanks = [];
      for (let i = start; i <= last; i++) {
        const blank = lines.get(i);
        if (blank.isWrapped || blank.getTrimmedLength() !== 0) return false;
        blanks.push(blank);
      }
      for (let index = 0; index < rows.length; index++) {
        const line = archivedRow(terminal.cols, rows[index].packed);
        line.isWrapped = rows[index].wrapped;
        if (start + index <= last) lines.set(start + index, line);
        else lines.push(line);
      }
      for (let i = 0; i < blanks.length; i++) {
        const to = start + rows.length + i;
        if (to <= last) lines.set(to, blanks[i]);
        else lines.push(blanks[i]);
      }
      buffer.ybase += rows.length;
      buffer.ydisp = buffer.ybase;
      return true;
    }

    function track(lines) {
      for (const subscription of subscriptions) subscription.dispose();
      cache.clear();
      trackedLines = lines;
      scanned = 0;
      subscriptions = [
        lines.onTrim(count => { scanned = Math.max(0, scanned - count); }),
        lines.onInsert(() => { scanned = 0; }),
        lines.onDelete(() => { scanned = 0; })
      ];
    }

    function compact(maxRows = 2048, timeBudgetMs = 4) {
      if (disposed || failed) return;
      try {
        compactRows(maxRows, timeBudgetMs);
      } catch (error) {
        failed = true;
        if (timer !== null) { clearTimeout(timer); timer = null; }
        onError(error);
      }
    }

    function compactRows(maxRows, timeBudgetMs) {
      const normal = buffers.normal;
      if (trackedLines !== normal.lines) track(normal.lines);
      const limit = Math.max(0, normal.ybase - hotRows);
      scanned = Math.min(scanned, limit);
      const deadline = performance.now() + timeBudgetMs;
      let visited = 0;
      while (scanned < limit && visited < maxRows) {
        const line = trackedLines.get(scanned);
        if (Object.getPrototypeOf(line) !== compactPrototype) {
          trackedLines.set(scanned, archive(line));
        }
        scanned++;
        if (++visited % 32 === 0 && performance.now() >= deadline) break;
      }
      if (scanned < limit && timer === null) {
        timer = setTimeout(() => { timer = null; compact(); }, 0);
      }
    }

    // Reset replaces the normal buffer even when RX is idle. Detach the old
    // row list and its decoded cells without waiting for another write/resize.
    const bufferSubscription = buffers.onBufferActivate(() => {
      if (trackedLines !== buffers.normal.lines) track(buffers.normal.lines);
    });
    let columns = terminal.cols;
    const resizeSubscription = terminal.onResize(() => {
      // Only column changes reflow history. On a height change compactRows
      // already adjusts the scan position to the new viewport boundary.
      if (terminal.cols !== columns) {
        columns = terminal.cols;
        scanned = 0;
      }
      compact();
    });
    return {
      compact,
      appendHistory,
      archive,
      wrapAscii,
      withRowCapacity,
      dispose() {
        disposed = true;
        if (timer !== null) clearTimeout(timer);
        bufferSubscription.dispose();
        resizeSubscription.dispose();
        for (const subscription of subscriptions) subscription.dispose();
        // Keep rows readable if the owner disposes the adapter before xterm.
        for (const line of cache) {
          line._packedCells = pack(line._denseCells);
          line._denseCells = null;
        }
        cache.clear();
      }
    };
  }

  root.SerialMonitorCompactScrollback = { install, pack, packAscii, unpack, asciiLength };
  if (typeof module === 'object') module.exports = root.SerialMonitorCompactScrollback;
})(globalThis);

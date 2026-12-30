// Run with: node --test scripts/test_xterm_queue.mjs
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { test } from 'node:test';
import { runInNewContext } from 'node:vm';

const html = readFileSync(new URL('../SerialMonitor.WinUI/Assets/xterm/index.html', import.meta.url), 'utf8');
function section(start, end) {
  const from = html.indexOf(start);
  const to = html.indexOf(end, from);
  assert.ok(from >= 0 && to > from, `Missing xterm section: ${start}`);
  return html.slice(from, to);
}

function createBridge(document) {
  const pending = [];
  const messages = [];
  const rendered = [];
  const terminal = {
    write: (text, callback) => pending.push(() => {
      rendered.push(text);
      callback?.();
    }),
    scrollToBottom() {},
    reset() { rendered.length = 0; }
  };
  const window = {
    document,
    requestAnimationFrame: callback => pending.push(callback),
    setTimeout: callback => pending.push(callback),
    chrome: { webview: {
      postMessage: message => messages.push(message),
      addEventListener(name, callback) {
        if (name === 'message') window.receive = data => callback({ data });
        if (name === 'sharedbufferreceived') window.receiveBuffer = callback;
      }
    } }
  };
  const context = {
    TextDecoder,
    directInputSessionId: 0,
    pendingLocalEchoChunks: 0,
    compactScrollback: { compact() {} },
    window, terminal, console: { error() {} },
    invalidateLogicalLineStartRows() {},
    queueHexSelectionHintUpdate() {},
    hideHexSelectionHint() {},
    resetParsedLogLineIds() {}
  };
  runInNewContext(
    section('    const appendQueue = [];', '    const contextMenu =') +
    section('    function normalizeLogText(', '    function isAtBottom()') +
    section('    window.serialMonitorAppendLog =', '    window.serialMonitorScrollToBottom =') +
    section('    window.serialMonitorGetAppendQueueState =', '    window.serialMonitorShowRestoreOverlay ='),
    context);
  return { window, terminal, context, messages, pending, renderedText: () => rendered.join(''), flush() {
    for (let count = 0; pending.length; count++) {
      assert.ok(count < 100, 'Queue did not settle');
      pending.shift()(); // xterm invokes write callbacks asynchronously, outside write().
    }
  } };
}

function visibilityBridge() {
  let visibility;
  const document = { hidden: false, addEventListener(name, fn) {
    if (name === 'visibilitychange') visibility = fn;
  } };
  const bridge = createBridge(document);
  const { window } = bridge;
  const frames = new Map();
  let next = 0;
  window.requestAnimationFrame = fn => { frames.set(++next, fn); return next; };
  window.cancelAnimationFrame = id => frames.delete(id);
  return { ...bridge, frames, hide(hidden = true) { document.hidden = hidden; visibility(); } };
}

function directBridge() {
  const bridge = visibilityBridge();
  Object.assign(bridge.terminal, { options: {}, focus() {} });
  Object.assign(bridge.context, {
    directInputSessionId: 7, directInputLocalEcho: true, directInputLocked: false,
    consoleInput: { normalizeReceived: text => text, resetReceive() {} },
    directInputEcho: { needsWrap: () => false, render: text => text },
    hexReflow: { cancel: () => false }, directSearch: { setSession() {} },
    resetDirectEchoRange() {}, reportDirectEchoError(error) { throw error; }
  });
  runInNewContext(section('    window.serialMonitorSetDirectInput =', '    let echoNextInput = false;'),
    bridge.context);
  return bridge;
}

test('hiding the WebView completes the in-flight log even when animation frames stop', () => {
  const { window, messages, flush, renderedText, hide, frames } = visibilityBridge();
  window.serialMonitorAppendLog('posted', true, 1);
  hide();
  assert.equal(messages.length, 0);
  flush();
  assert.equal(renderedText(), 'posted');
  assert.equal(frames.size, 0);
  window.serialMonitorAppendLog(' in transit', true, 2);
  flush();
  hide(false);
  window.serialMonitorAppendLog(' visible', true, 3);
  assert.equal(frames.size, 1);
  for (const frame of frames.values()) frame();
  flush();
  assert.equal(renderedText(), 'posted in transit visible');
  assert.deepEqual(messages.map(m => [m.requestId, m.success]), [[1,true],[2,true],[3,true]]);
});

test('direct RX arriving after hide waits for parsing but never a suspended frame', () => {
  const { window, hide, frames, messages, flush, renderedText } = directBridge();
  hide();
  assert.equal(window.serialMonitorAppendDirectOutput('RX', 7, true, 1), true);
  assert.equal(frames.size, 0);
  assert.equal(messages.length, 0);
  flush();
  assert.equal(renderedText(), 'RX');
  assert.equal(window.serialMonitorAppendDirectOutput('stale', 6, true, 2), false);
  hide(false);
  window.serialMonitorAppendDirectOutput('next', 7, true, 3);
  assert.equal(frames.size, 1);
  for (const frame of frames.values()) frame();
  flush();
  assert.equal(renderedText(), 'RXnext');
  assert.deepEqual(messages.map(m => [m.requestId, m.success]), [[1,true],[2,false],[3,true]]);
});

test('a late direct message cannot start a write between the idle check and OFF', () => {
  const { window, terminal, context, messages, hide, flush, renderedText } = directBridge();
  window.serialMonitorStartLogMessages(0);
  hide();
  const write = terminal.write;
  terminal.write = (text, done) => { if (text !== 'old') write(text, done); };
  window.serialMonitorRetireDirectWrite(7, 12);
  assert.equal(window.serialMonitorGetAppendQueueState().writing, false);
  window.receive({type: 'terminalWrite', sessionId: 7, requestId: 12, text: 'old'});
  assert.equal(window.serialMonitorAppendDirectOutput('old', 7, true, 13), false);
  assert.equal(window.serialMonitorGetAppendQueueState().writing, false);
  hide(false);
  window.serialMonitorSetDirectInputLocked(7, false);
  context.sendDirectInput('late');
  assert.equal(messages.some(message => message.type === 'terminalInput'), false);
  assert.equal(window.serialMonitorSetDirectInput(false, 7), true);
  window.receive({type: 'terminalWrite', sessionId: 0, requestId: 14, text: 'new', catchUp: true});
  flush();
  assert.equal(renderedText(), 'new');
  assert.deepEqual(messages.map(m => [m.requestId, m.success]), [[12,false],[13,false],[14,true]]);
});

test('retiring cancels queued direct RX and echo without affecting the replacement session', () => {
  const { window, context, messages, frames, hide, flush, renderedText } = directBridge();
  window.serialMonitorStartLogMessages(0);
  context.sendDirectInput('old key');
  window.receive({type: 'terminalWrite', sessionId: 7, requestId: 1, text: 'unparsed'});
  window.serialMonitorRetireDirectWrite(7, 1);
  assert.equal(frames.size, 0);
  assert.equal(context.pendingLocalEchoChunks, 0);
  assert.equal(window.serialMonitorGetAppendQueueState().queueLength, 0);
  window.serialMonitorSetDirectInput(true, 8, false);
  window.serialMonitorRetireDirectWrite(7, 100);
  hide();
  window.receive({type: 'terminalWrite', sessionId: 8, requestId: 2, text: 'next'});
  flush();
  assert.deepEqual(messages.filter(m => m.requestId).map(m => [m.requestId, m.success]), [[1,false],[2,true]]);
  assert.equal(renderedText(), '\x18\x1b[0mnext');
});

test('direct completion evidence is exact, parser-confirmed and session-specific', () => {
  const { window, hide, flush } = directBridge();
  hide();
  window.serialMonitorAppendDirectOutput('RX', 7, false, 40);
  assert.equal(window.serialMonitorDirectWriteCompleted(7, 40), false);
  flush();
  assert.equal(window.serialMonitorDirectWriteCompleted(7, 40), true);
  assert.equal(window.serialMonitorDirectWriteCompleted(7, 41), false);
  assert.equal(window.serialMonitorDirectWriteCompleted(8, 40), false);
  window.serialMonitorRetireDirectWrite(7, 40);
  assert.equal(window.serialMonitorDirectWriteCompleted(7, 40), false);
  window.serialMonitorSetDirectInput(true, 8, false);
  assert.equal(window.serialMonitorDirectWriteCompleted(8, 40), false);
});

for (const originalFirst of [true, false]) {
  test('retiring a direct write settles only its own request, original first: ' + originalFirst, () => {
    const { window, terminal, hide, messages, pending, flush } = directBridge();
    hide();
    const write = terminal.write;
    let delayed;
    terminal.write = (text, done) => {
      if (text === 'old') delayed = done;
      else write(text, done);
    };
    window.serialMonitorAppendDirectOutput('old', 7, true, 1);
    window.serialMonitorRetireDirectWrite?.(6);
    assert.equal(pending.length, 0, 'a stale OFF must not touch the current parser');
    window.serialMonitorRetireDirectWrite?.(7);
    window.serialMonitorRetireDirectWrite?.(7);
    assert.equal(pending.length, 1, 'one parser check per interrupted write');
    assert.equal(window.serialMonitorGetAppendQueueState().writing, true, 'still waiting for xterm');
    if (originalFirst) delayed();
    flush();
    assert.equal(window.serialMonitorGetAppendQueueState().writing, false);
    assert.deepEqual(messages.map(m => [m.requestId, m.success]), [[1, originalFirst]]);

    window.serialMonitorSetDirectInput(true, 8, false);
    window.serialMonitorAppendDirectOutput('new', 8, true, 2);
    if (!originalFirst) delayed();
    assert.equal(window.serialMonitorGetAppendQueueState().writing, true, 'old callback cannot release a new write');
    flush();
    assert.deepEqual(messages.map(m => [m.requestId, m.success]), [[1, originalFirst], [2, true]]);
  });
}

for (const echo of ['', 'abc\r\ndef']) {
  test('hide after posting direct RX preserves parser order' + (echo ? ' behind local echo' : ''), () => {
    const { window, context, hide, frames, messages, pending, flush, renderedText } = directBridge();
    if (echo) context.sendDirectInput(echo);
    window.serialMonitorAppendDirectOutput('RX', 7, true, 4);
    assert.equal(frames.size, 1);
    hide();
    assert.equal(frames.size, 0);
    if (echo) pending.shift()();
    assert.ok(!messages.some(m => m.type === 'xtermAppendCompleted'));
    flush();
    assert.equal(renderedText(), echo + 'RX');
    assert.equal(context.pendingLocalEchoChunks, 0);
    const results = messages.filter(m => m.type === 'xtermAppendCompleted');
    assert.deepEqual(results.map(m => [m.requestId, m.success]), [[4,true]]);
  });
}

test('a session change while hidden cancels RX and the remaining local echo', () => {
  const { window, context, hide, messages, flush, renderedText } = directBridge();
  context.sendDirectInput('first\r\nold');
  window.serialMonitorAppendDirectOutput('stale', 7, true, 1);
  hide();
  assert.equal(window.serialMonitorSetDirectInput(true, 8, true), true);
  window.serialMonitorAppendDirectOutput('new', 8, true, 2);
  flush();
  assert.equal(renderedText(), 'first\x18\x1b[0mnew');
  assert.equal(context.pendingLocalEchoChunks, 0);
  const results = messages.filter(m => m.type === 'xtermAppendCompleted');
  assert.deepEqual(results.map(m => [m.requestId, m.success]), [[1,false],[2,true]]);
});

test('a canceled frame cannot hold the next restore behind a hidden tab', () => {
  const { window, messages, flush, renderedText } = createBridge();
  window.requestAnimationFrame = () => 17;
  window.serialMonitorAppendLog('canceled', true, 1);
  window.serialMonitorCancelPendingWrites(1);
  window.serialMonitorAppendLog('restored', false, 2, true);
  flush();
  assert.equal(renderedText(), 'restored');
  assert.deepEqual(messages.map(m => [m.requestId, m.success]), [[1,false],[2,true]]);
});

test('frame diagnostics measure only the visible live animation wait, excluding parse time and restores', () => {
  const { window, pending, messages, flush } = createBridge();
  let now = 0;
  window.performance = { now: () => now };
  window.document = { hidden: false };
  window.serialMonitorAppendLog('live', true, 1);
  now = 110;
  pending.shift()();
  now += 900;
  flush();
  assert.equal(messages[0].frameWaitMs, 110);
  window.serialMonitorAppendLog('fast', false, 2);
  now += 20;
  flush();
  window.serialMonitorAppendLog('restore', false, 3, true);
  now += 300;
  flush();
  window.serialMonitorAppendLog('hidden', true, 4);
  window.document.hidden = true;
  now += 500;
  flush();
  assert.deepEqual(messages.map(m => m.requestId), [1, 2, 3, 4]);
  assert.ok(messages.slice(1).every(m => m.success && !('frameWaitMs' in m)));
});

test('host data is acknowledged after parsing, with no replay after cancel or reload', () => {
  const bridge = createBridge();
  const { window, messages } = bridge;
  const send = (requestId, text, replace = false, sessionId = 0) =>
    window.receive({ type: 'terminalWrite', requestId, text, replace, sessionId, autoScroll: false });
  assert.equal(typeof window.serialMonitorStartLogMessages, 'function');
  send(1, 'before initialization');
  assert.equal(messages.pop().success, false);
  assert.equal(window.serialMonitorStartLogMessages(2), true);
  window.receive({ type: 'contextMenuResult', id: 3 });
  assert.equal(messages.length, 0);
  send(2, 'old navigation');
  assert.equal(messages.pop().success, false);
  const text = "'\"\\n\u0000한글😀\x1b[31m";
  send(3, text);
  assert.equal(messages.length, 0);
  bridge.flush();
  assert.equal(bridge.renderedText(), text);
  assert.equal(messages.pop().success, true);
  window.serialMonitorCancelPendingWrites(4);
  send(4, 'arrived after cancellation');
  assert.equal(messages.pop().success, false);
  window.serialMonitorBeginReplaceLog(5);
  send(5, 'overtaken by restore');
  assert.equal(messages.pop().success, false);
  send(6, 'first', true);
  assert.equal(messages.length, 0);
  bridge.flush();
  send(7, 'second', true);
  bridge.flush();
  assert.deepEqual(messages.map(m => [m.requestId, m.success]), [[6, true], [7, true]]);
  send(7, 'duplicate');
  send(8, 'wrong session', false, 12);
  bridge.flush();
  assert.equal(messages.at(-1).success, false);
  assert.equal(bridge.renderedText(), 'firstsecond');
});

test('shared restores release each mapping immediately and acknowledge only parsed, current writes', () => {
  const bridge = createBridge();
  const { window, messages } = bridge;
  const releases = [];
  window.chrome.webview.releaseBuffer = view => releases.push(view);
  const send = (requestId, text, replace = false) => {
    const bytes = Buffer.from(text, 'utf16le');
    const view = bytes.buffer.slice(bytes.byteOffset, bytes.byteOffset + bytes.byteLength);
    window.receiveBuffer({ getBuffer: () => view,
      additionalData: { type: 'terminalRestore', requestId, replace } });
    assert.equal(releases.at(-1), view);
  };
  window.serialMonitorStartLogMessages(0);
  const value = '\ufeff한글😀\0\x1b[31mZ';
  send(1, value, true);
  assert.equal(messages.length, 0);
  bridge.flush();
  send(2, 'end');
  assert.equal(messages.length, 1);
  bridge.flush();
  assert.equal(bridge.renderedText(), value + 'end');
  window.serialMonitorCancelPendingWrites(3);
  send(3, 'stale');
  bridge.flush();
  assert.equal(messages.at(-1).success, false);
  assert.equal(bridge.renderedText(), value + 'end');
  assert.equal(releases.length, 3);
});

test('live shared buffers keep frame pacing, scroll policy and a single parser acknowledgement', () => {
  const bridge = createBridge();
  const { window, terminal, messages, pending } = bridge;
  let releases = 0, scrolls = 0, frames = 0;
  terminal.scrollToBottom = () => scrolls++;
  window.requestAnimationFrame = callback => { frames++; pending.push(callback); };
  window.chrome.webview.releaseBuffer = () => releases++;
  window.serialMonitorStartLogMessages(0);
  const text = '\ufeff한글🚀\x1b[31mRX < abc\0\r\n';
  for (const id of [1, 2, 2]) {
    window.receiveBuffer({ getBuffer: () => Buffer.from(text, 'utf16le'),
      additionalData: { type: 'terminalLive', requestId: id, autoScroll: id === 1 } });
    bridge.flush();
  }
  assert.equal(releases, 3);
  assert.equal(frames, 2);
  assert.equal(scrolls, 1);
  assert.equal(bridge.renderedText(), text + text);
  assert.deepEqual(messages.map(m => [m.requestId, m.success]), [[1, true], [2, true], [2, false]]);
});

test('a large HEX packet yields between writes, never interleaves or acknowledges an incomplete packet', () => {
  const bridge = createBridge();
  const { window, terminal, messages, pending } = bridge;
  const text = '\x1b]777;1,2\x07' + 'AB '.repeat(65536) + '\r\n';
  const parts = [], write = terminal.write;
  terminal.write = (part, callback) => { parts.push(part); write(part, callback); };
  window.serialMonitorAppendLog(text, true, 1);
  window.serialMonitorAppendLog('next', true, 2);
  pending.shift()();
  pending.shift()();
  assert.equal(messages.length, 0);
  assert.equal(parts.length, 1);
  bridge.flush();
  assert.ok(parts.every(part => part.length <= 65536));
  assert.equal(bridge.renderedText(), text + 'next');
  assert.deepEqual(messages.map(m => [m.requestId, m.success]), [[1, true], [2, true]]);
});

test('clear during a sliced packet discards the remaining suffix and allows new traffic', () => {
  const bridge = createBridge();
  const { window, pending, messages } = bridge;
  window.serialMonitorAppendLog('AB '.repeat(65536), false, 1);
  pending.shift()();
  pending.shift()();
  window.serialMonitorCancelPendingWrites(1);
  window.serialMonitorAppendLog('fresh', false, 2);
  bridge.flush();
  assert.deepEqual(messages.map(m => [m.requestId, m.success]), [[1, false], [2, true]]);
  assert.equal(bridge.renderedText().length <= 65536 + 'fresh'.length, true);
  assert.ok(bridge.renderedText().endsWith('fresh'));
});

test('a failure on a later slice releases the queue without replay or a success acknowledgement', () => {
  const bridge = createBridge();
  const { window, terminal, messages } = bridge;
  let writes = 0;
  const write = terminal.write;
  terminal.write = (part, callback) => {
    if (++writes === 2) throw new Error('second write failed');
    write(part, callback);
  };
  window.serialMonitorAppendLog('x'.repeat(65535) + '🛠' + 'no replay', false, 1);
  window.serialMonitorAppendLog('next', false, 2);
  bridge.flush();
  assert.deepEqual(messages.map(m => [m.requestId, m.success]), [[1, false], [2, true]]);
  assert.equal(bridge.renderedText(), 'x'.repeat(65535) + 'next');
});

test('a failed shared restore is rejected without queuing text or consuming the next request', () => {
  const { window, messages, flush, renderedText } = createBridge();
  window.serialMonitorStartLogMessages(0);
  window.receiveBuffer({
    getBuffer: () => { throw new Error('mapping unavailable'); },
    additionalData: { type: 'terminalRestore', requestId: 1, replace: false }
  });
  assert.equal(messages[0].requestId, 1);
  assert.equal(messages[0].success, false);
  window.receive({ type: 'terminalWrite', requestId: 2, text: 'live' });
  flush();
  assert.equal(renderedText(), 'live');
  assert.equal(messages[1].success, true);
});

test('restore deltas start without an extra animation frame and still wait for parsing', () => {
  const bridge = createBridge();
  const { window, pending, messages } = bridge;
  let frames = 0;
  window.requestAnimationFrame = callback => { frames++; pending.push(callback); };
  window.serialMonitorStartLogMessages(0);
  const send = (requestId, text, catchUp) =>
    window.receive({ type: 'terminalWrite', requestId, text, catchUp, autoScroll: false, sessionId: 0 });
  for (let id = 1; id <= 5; id++) {
    send(id, 'restored ' + id + '\r\n', true);
    assert.equal(frames, 0);
    assert.equal(messages.length, id - 1);
    bridge.flush();
    assert.equal(messages.at(-1).requestId, id);
    assert.equal(messages.at(-1).success, true);
  }
  send(6, 'live', false);
  assert.equal(frames, 1);
  send(7, 'later', true);
  assert.equal(messages.length, 5);
  bridge.flush();
  assert.equal(bridge.renderedText().endsWith('livelater'), true);
  assert.deepEqual(messages.map(m => m.requestId), [1, 2, 3, 4, 5, 6, 7]);
});

test('an interrupted, uncommitted replacement does not block the next recovery', () => {
  const bridge = createBridge();
  bridge.window.serialMonitorBeginReplaceLog();
  bridge.window.serialMonitorQueueReplaceChunk('old snapshot');
  const state = bridge.window.serialMonitorGetAppendQueueState();
  assert.equal(state.queueLength, 0, 'Uncommitted chunks cannot drain and must not keep the idle wait busy');
  assert.equal(state.writing, false);
  bridge.window.serialMonitorBeginReplaceLog();
  bridge.window.serialMonitorQueueReplaceChunk('fresh snapshot');
  bridge.window.serialMonitorCommitReplaceLog(false);
  assert.equal(bridge.window.serialMonitorGetAppendQueueState().writing, true);
  bridge.window.serialMonitorAppendLog('TX after reconnect', true, 1);
  bridge.flush();
  assert.equal(bridge.messages[0].success, true);
  assert.equal(bridge.window.serialMonitorGetAppendQueueState().writing, false);
});

test('a scroll failure in an async append callback releases the queue and reports failure', () => {
  const bridge = createBridge();
  bridge.terminal.scrollToBottom = () => { throw new Error('scroll failed'); };
  bridge.window.serialMonitorAppendLog('first TX', true, 1);
  bridge.flush();
  assert.equal(bridge.messages[0].success, false);
  assert.equal(bridge.window.serialMonitorGetAppendQueueState().writing, false);
  bridge.terminal.scrollToBottom = () => {};
  bridge.window.serialMonitorAppendLog('next TX', true, 2);
  bridge.flush();
  assert.equal(bridge.messages[1].success, true);
});

test('replacement callback failure releases writes and reports the failed redraw', () => {
  const bridge = createBridge();
  bridge.window.serialMonitorBeginReplaceLog();
  bridge.window.serialMonitorQueueReplaceChunk('snapshot');
  bridge.window.serialMonitorCommitReplaceLog(false, 100);
  bridge.context.invalidateLogicalLineStartRows = () => { throw new Error('render failed'); };
  bridge.flush();
  assert.equal(bridge.window.serialMonitorGetAppendQueueState().writing, false);
  assert.equal(bridge.messages[0].type, 'xtermAppendCompleted');
  assert.equal(bridge.messages[0].requestId, 100);
  assert.equal(bridge.messages[0].success, false);
  bridge.context.invalidateLogicalLineStartRows = () => {};
  bridge.window.serialMonitorAppendLog('next TX', true, 1);
  bridge.flush();
  assert.equal(bridge.messages[1].success, true);
});

test('oversized fallback restores yield without splitting surrogate pairs, CRLF or the acknowledgement', () => {
  const { window, terminal, pending, messages, renderedText, flush } = createBridge();
  const payload = 'x'.repeat(65535) + '🙂' + '한'.repeat(65533) + '\r\n' + 'AA '.repeat(40000);
  const parts = [];
  const write = terminal.write;
  terminal.write = (s, done) => { parts.push(s); write(s, done); };
  window.serialMonitorBeginReplaceLog();
  window.serialMonitorQueueReplaceChunk(payload);
  window.serialMonitorCommitReplaceLog(false, 101);
  window.serialMonitorAppendLog('next', true, 102);
  pending.shift()();
  assert.equal(messages.length, 0);
  flush();
  assert.ok(parts.every(p => p.length <= 65536 && !/[\ud800-\udbff\r]$/.test(p)));
  assert.equal(renderedText(), payload + 'next');
  assert.deepEqual(messages.map(m => [m.requestId, m.success]), [[101, true], [102, true]]);
});

test('an old parser callback cannot release a newer replacement or replay its canceled suffix', () => {
  const { window, pending, messages, renderedText, flush } = createBridge();
  window.serialMonitorBeginReplaceLog();
  window.serialMonitorQueueReplaceChunk('x'.repeat(200000));
  window.serialMonitorCommitReplaceLog(false, 1);
  window.serialMonitorCancelPendingWrites(1);
  window.serialMonitorBeginReplaceLog(1);
  window.serialMonitorQueueReplaceChunk('new');
  window.serialMonitorCommitReplaceLog(false, 2);
  pending.shift()();
  assert.equal(window.serialMonitorGetAppendQueueState().writing, true);
  assert.equal(window.serialMonitorCommitReplaceLog(false, 3), false);
  flush();
  assert.ok(renderedText().length <= 65536 + 3);
  assert.ok(renderedText().endsWith('new'));
  assert.deepEqual(messages.map(m => [m.requestId, m.success]).sort(), [[1, false], [2, true]]);
});

test('a replacement is acknowledged only after all chunks have finished parsing', () => {
  const bridge = createBridge();
  bridge.window.serialMonitorBeginReplaceLog();
  bridge.window.serialMonitorQueueReplaceChunk('first chunk');
  bridge.window.serialMonitorQueueReplaceChunk('last chunk');
  assert.equal(bridge.window.serialMonitorCommitReplaceLog(false, 100), true);
  assert.equal(bridge.messages.length, 0);
  bridge.pending.shift()();
  assert.equal(bridge.messages.length, 0, 'The first parsed chunk is not a completed snapshot');
  bridge.flush();
  assert.equal(bridge.messages.length, 1);
  assert.equal(bridge.messages[0].requestId, 100);
  assert.equal(bridge.messages[0].success, true);
});

test('partial replacement failure stays failed when idle, then a new replacement restores every chunk', () => {
  const bridge = createBridge();
  const chunks = ['first\r\n', 'middle\r\n', 'last\r\n'];
  let parsedChunks = 0;
  bridge.window.serialMonitorBeginReplaceLog();
  for (const chunk of chunks) bridge.window.serialMonitorQueueReplaceChunk(chunk);
  bridge.context.invalidateLogicalLineStartRows = () => {
    if (++parsedChunks === 2) throw new Error('injected middle-chunk callback failure');
  };
  bridge.window.serialMonitorCommitReplaceLog(false, 100);
  bridge.flush();

  assert.equal(bridge.renderedText(), chunks.slice(0, 2).join(''));
  assert.equal(bridge.window.serialMonitorGetAppendQueueState().queueLength, 0);
  assert.equal(bridge.window.serialMonitorGetAppendQueueState().writing, false);
  assert.equal(bridge.messages.length, 1);
  assert.equal(bridge.messages[0].requestId, 100);
  assert.equal(bridge.messages[0].success, false, 'Idle must not turn a partial render into success');

  bridge.context.invalidateLogicalLineStartRows = () => {};
  bridge.window.serialMonitorBeginReplaceLog();
  for (const chunk of chunks) bridge.window.serialMonitorQueueReplaceChunk(chunk);
  bridge.window.serialMonitorCommitReplaceLog(false, 101);
  assert.equal(bridge.messages.length, 1, 'Retry must wait for its own completion');
  bridge.flush();

  assert.equal(bridge.messages.length, 2);
  assert.equal(bridge.messages[1].requestId, 101);
  assert.equal(bridge.messages[1].success, true);
  assert.equal(bridge.renderedText(), chunks.join(''), 'Restore the full snapshot without missing or duplicate chunks');
  assert.equal(bridge.messages[0].success, false, 'Retry success must not overwrite the failed operation');
});

test('canceling a replacement drains the in-flight write before accepting the next TX', () => {
  const bridge = createBridge();
  bridge.window.serialMonitorBeginReplaceLog();
  bridge.window.serialMonitorQueueReplaceChunk('first chunk');
  bridge.window.serialMonitorQueueReplaceChunk('canceled chunk');
  bridge.window.serialMonitorCommitReplaceLog(false, 100);
  bridge.window.serialMonitorCancelPendingWrites();
  assert.equal(bridge.window.serialMonitorGetAppendQueueState().writing, true);
  assert.equal(bridge.messages.length, 0, 'Cancellation must wait for the in-flight parser callback');
  bridge.window.serialMonitorAppendLog('TX after cancel', true, 1);
  bridge.flush();
  assert.equal(bridge.messages[0].requestId, 100);
  assert.equal(bridge.messages[0].success, false);
  assert.equal(bridge.messages[1].requestId, 1);
  assert.equal(bridge.messages[1].success, true);
  assert.equal(bridge.window.serialMonitorGetAppendQueueState().writing, false);
  assert.equal(bridge.window.serialMonitorGetAppendQueueState().queueLength, 0);
});

test('an empty startup snapshot acknowledges completion without waiting for a write', () => {
  const bridge = createBridge();
  bridge.window.serialMonitorBeginReplaceLog();
  bridge.window.serialMonitorCommitReplaceLog(false, 100);
  assert.equal(bridge.messages.length, 1);
  assert.equal(bridge.messages[0].requestId, 100);
  assert.equal(bridge.messages[0].success, true);
  assert.equal(bridge.window.serialMonitorGetAppendQueueState().writing, false);
});

test('streamed replacement commits consecutive chunks without clearing earlier chunks or retaining consumed text', () => {
  const bridge = createBridge();
  bridge.window.serialMonitorBeginReplaceLog();
  for (let i = 0; i < 200; i++) {
    bridge.window.serialMonitorQueueReplaceChunk(`chunk ${i}\n`);
    assert.equal(bridge.window.serialMonitorCommitReplaceLog(false, i + 1), true);
    bridge.flush();
    assert.equal(bridge.messages[i].success, true);
    assert.equal(bridge.messages[i].requestId, i + 1);
    assert.equal(runInNewContext('replaceQueue.length', bridge.context), 0);
  }
  assert.equal(bridge.renderedText(), Array.from({ length: 200 }, (_, i) => `chunk ${i}\r\n`).join(''));
  bridge.window.serialMonitorAppendLog('live after snapshot', true, 201);
  bridge.flush();
  assert.equal(runInNewContext('appendQueue.filter(Boolean).length', bridge.context), 0);
  assert.equal(bridge.messages[200].success, true);
});

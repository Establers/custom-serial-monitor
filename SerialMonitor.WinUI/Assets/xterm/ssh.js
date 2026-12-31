'use strict';

// No serial bridge, TX history, local echo or log capture in this document.
const host = window.chrome.webview;
const surface = document.getElementById('terminal');
let session = 0;
let terminal;
let fit;
let tools;
let settings;
let pasting = false;
let composing = false;
const post = (type, fields) => host.postMessage({ type, session, ...fields });

// This WebView owns the console and its find box. Monaco handles the same
// gesture in its own WebView. Plain Ctrl+P still belongs to the shell.
document.addEventListener('keydown', event => {
  if (settings?.conptyBuild || !serialMonitorShortcuts.matches('SshQuickCommands', event)) return;
  event.preventDefault();
  event.stopImmediatePropagation();
  if (session && !event.repeat) post('shortcut', { action: 'SshQuickCommands' });
}, true);

// Capture keyboard and menu pastes before xterm's own listener. Its paste API
// still normalizes newlines and adds bracketed paste markers exactly once.
surface.addEventListener('paste', event => {
  event.preventDefault();
  event.stopPropagation();
  if (!session) return;
  const text = event.clipboardData?.getData('text/plain');
  if (!text) return;
  if (text.length > settings.maxPasteLength) return post('pasteTooLarge');
  pasting = true;
  try { terminal.paste(text); }
  finally { pasting = false; }
}, true);

const resize = () => {
  if (surface.clientWidth && surface.clientHeight) fit.fit();
};
// Keep wheel zoom local to this tab and fit at most once per frame.
let zoom, zoomFrame;
surface.addEventListener('wheel', event => {
  if (!terminal || !event.deltaY || !serialMonitorShortcuts.controlOnly(event)) return;
  event.preventDefault();
  event.stopPropagation();
  zoom = Math.min(32, Math.max(10, (zoom ?? settings.fontSize) - Math.sign(event.deltaY)));
  if (!zoomFrame) zoomFrame = requestAnimationFrame(() => {
    zoomFrame = 0;
    if (zoom !== undefined && zoom !== terminal.options.fontSize) {
      terminal.options.fontSize = zoom;
      resize();
    }
  });
}, { capture: true, passive: false });
function configure() {
  const { fontFamily, light } = settings;
  surface.classList.toggle('local', !!settings.conptyBuild);
  const fontSize = zoom ?? settings.fontSize;
  const theme = light ?
    { background: '#ffffff', foreground: '#1b1b1b', cursor: '#1b1b1b', selectionBackground: '#add6ff',
      red: '#c50f1f', green: '#107c10', yellow: '#765b00', blue: '#005a9e', cyan: '#00666f' } :
    { background: '#0c0d0e', foreground: '#d6d6d6', cursor: '#d6d6d6', selectionBackground: '#375a7f',
      red: '#d9534f', green: '#5cb85c', yellow: '#f0ad4e', blue: '#61afef', cyan: '#5bc0de' };
  document.body.style.background = theme.background;
  terminal.options = { fontSize, fontFamily, theme };
  tools.configure(settings);
  resize();
  document.fonts.ready.then(resize);
}

function create(id) {
  // The search controls live outside xterm. Keep the active editor through
  // a reconnect, but never carry its text across an explicit login clear.
  tools?.dispose(id !== 0 && tools.editing());
  terminal?.dispose();
  session = id;
  composing = false;
  terminal = new Terminal({
    ...(settings.conptyBuild ? { windowsPty: { backend: 'conpty', buildNumber: settings.conptyBuild } } : {}),
    fontFamily: settings.fontFamily, fontSize: settings.fontSize,
    allowProposedApi: true, disableStdin: !id, scrollback: 5000, convertEol: false, cursorBlink: true,
    minimumContrastRatio: 4.5, linkHandler: { activate() {} }
  });
  fit = new FitAddon.FitAddon();
  terminal.loadAddon(fit);
  terminal.open(surface);
  tools = sshSearch(terminal);
  terminal.onResize(({ cols, rows }) => post('resize', { cols, rows }));
  if (settings.conptyBuild && id) {
    let scrolled = false;
    for (const type of ['compositionstart', 'compositionend']) {
      terminal.textarea.addEventListener(type, () => {
        if (session !== id) return;
        composing = type === 'compositionstart';
        post('viewChanged');
      });
    }
    terminal.onScroll(() => {
      if (session !== id) return;
      const buffer = terminal.buffer.active;
      const next = buffer.viewportY !== buffer.baseY;
      if (next !== scrolled) { scrolled = next; post('viewChanged'); }
    });
  }
  // Bundled xterm fires onUserInput synchronously just before onData for
  // keyboard, IME, paste and mouse input. Replies have no such signal.
  // If the internal hook disappears, keep all input behind the active-tab gate.
  const core = terminal._core?.coreService;
  let userInput = false;
  const origin = core?.onUserInput?.(() => { userInput = true; });
  terminal.onData(data => {
    const reply = origin && !userInput;
    userInput = false;
    if (session === id && id) post(pasting ? 'paste' : reply ? 'reply' : 'input', { data });
  });
  terminal.attachCustomKeyEventHandler(event => {
    if (serialMonitorShortcuts.matches('SshFind', event)) {
      event.preventDefault();
      if (event.type === 'keydown') tools.open();
      return false;
    }
    const matches = action => serialMonitorShortcuts.matches(action, event);
    const action = serialMonitorShortcuts.terminalTabSwitch(event) ||
      ['NewSerialTab', 'ReopenSerialTab'].find(matches);
    if (action) {
      event.preventDefault();
      if (event.type === 'keydown' && !event.repeat) post('shortcut', { action });
      return false;
    }
    // Leave paste to WebView2 instead of sending Ctrl+V (0x16) to the PTY.
    if (matches('Paste')) return false;
    if (matches('Copy') && terminal.hasSelection()) {
      event.preventDefault();
      if (event.type === 'keydown' && !event.repeat) post('copy', { data: terminal.getSelection() });
      return false;
    }
    return true; // Ctrl+C with no selection must reach the PTY (SIGINT).
  });
  configure();
  post('resize', { cols: terminal.cols, rows: terminal.rows });
}

async function applySettings(data) {
  if (JSON.stringify(settings) === JSON.stringify(data)) return;
  if (settings?.fontSize !== data.fontSize) zoom = undefined;
  settings = data;
  // Measure the selected face before opening the PTY or refitting an existing session.
  try {
    await document.fonts.load(`${data.fontSize}px ${data.fontFamily}`);
  } catch { /* Use the CSS fallback stack. */ }
  if (settings !== data) return;
  if (terminal) {
    configure();
    return;
  }
  create(0);
  new ResizeObserver(resize).observe(surface);
  post('ready');
}

host.addEventListener('message', ({ data }) => {
  if (data.type === 'settings') {
    applySettings(data);
  } else if (data.type === 'find') {
    tools?.open();
  } else if (data.type === 'clearScreen' && data.session === session) {
    tools.close();
    terminal.clear();
  } else if (data.type === 'focusConsole' && data.session === session) {
    terminal.focus();
  } else if (data.type === 'selectAll') {
    const input = document.getElementById('query');
    if (document.activeElement === input) input.select();
    else terminal.selectAll();
  } else if (data.type === 'clear' && !session) {
    // After a failed first login there is no scrollback. Do not replace the
    // input twice between submitting the correction and starting the shell.
    if (data.keepEmpty && !terminal.textarea.value && !surface.querySelector('.composition-view.active'))
      tools.reset();
    else create(0);
  } else if (data.type === 'start') {
    create(data.session);
    if (!tools.editing()) terminal.focus();
  } else if (data.type === 'focus') {
    resize();
    if (!tools.editing()) terminal.focus();
  } else if (data.session === session && session) {
    if (data.type === 'stop') {
      session = 0;
      terminal.options.disableStdin = true;
    } else if (data.type === 'output') {
      const bytes = Uint8Array.from(atob(data.bytes), c => c.charCodeAt(0));
      terminal.write(bytes, () => {
        if (session === data.session) post('rendered', { sequence: data.sequence });
      });
    }
  }
});

// Called on demand by the local WebView host. Only inspect the live grid, never scrollback.
function terminalScreen(expected) {
  if (!settings?.conptyBuild || !session || session !== expected) return null;
  const { rows, cols, buffer, modes } = terminal;
  const active = buffer.active;
  const width = Math.min(cols, 512);
  const firstRow = Math.max(0, rows - Math.floor(24576 / width));
  let truncated = firstRow !== 0 || width !== cols, characters = 0;
  const lines = [], styles = [];
  const cell = buffer.active.getNullCell();
  for (let row = firstRow; row < rows; row++) {
    const line = active.getLine(active.baseY + row);
    let text = '', range;
    for (let x = 0; line && x < width; x++) {
      if (!line.getCell(x, cell) || !cell.getWidth()) continue;
      const size = cell.getWidth();
      const chars = cell.isInvisible() ? ' '.repeat(size) : cell.getChars() || ' ';
      if (characters + chars.length > 32768) { truncated = true; break; }
      characters += chars.length;
      text += chars;
      const fg = cell.getFgColor(), bg = cell.getBgColor();
      const inverse = !!cell.isInverse(), bold = !!cell.isBold(), underline = !!cell.isUnderline();
      const dim = !!cell.isDim(), italic = !!cell.isItalic(), strike = !!cell.isStrikethrough();
      if (fg < 0 && bg < 0 && !inverse && !bold && !underline && !dim && !italic && !strike) {
        range = null;
        continue;
      }
      const fgMode = cell.getFgColorMode(), bgMode = cell.getBgColorMode();
      if (range && range.end === x && range.fg === fg && range.bg === bg &&
          range.fgMode === fgMode && range.bgMode === bgMode &&
          range.dim === dim && range.italic === italic && range.strike === strike &&
          range.inverse === inverse && range.bold === bold && range.underline === underline) {
        range.end += size;
      } else if (styles.length < 512) {
        range = { row, start:x, end:x+size, fg, bg, fgMode, bgMode, inverse, bold, underline, dim, italic, strike };
        styles.push(range);
      } else { range = null; truncated = true; }
    }
    lines.push(text.trimEnd());
  }
  return { rows, cols, firstRow, lines, styles, truncated, composing,
    cursor: { x:active.cursorX, y:active.cursorY }, alternate:active.type === 'alternate',
    scrolled:active.viewportY !== active.baseY, applicationCursor:!!modes.applicationCursorKeysMode };
}

post('requestSettings');

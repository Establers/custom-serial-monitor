// No npm/browser dependencies: also runs in the Windows CI build matrix.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const root = path.resolve(__dirname, '..');
const context = vm.createContext({});
for (const file of ['app-shortcuts.json.js', 'shortcut-keys.js']) {
  vm.runInContext(fs.readFileSync(path.join(root, 'SerialMonitor.WinUI/Assets/xterm', file), 'utf8'), context);
}
const catalog = context.serialMonitorShortcuts;
const eventFor = text => {
  const parts = text.toUpperCase().split('+');
  return { key: parts.pop(), ctrlKey: parts.includes('CTRL'), altKey: parts.includes('ALT'),
    shiftKey: parts.includes('SHIFT'), metaKey: parts.includes('WIN') };
};
for (const gesture of catalog.reservedKeys) assert.equal(catalog.userShortcut(eventFor(gesture)), null, gesture);
for (const imeState of [{ isComposing: true }, { keyCode: 229 }]) {
  const save = { key:'Process', code:'KeyS', ctrlKey:true, ...imeState };
  assert.equal(catalog.composingSave(save),true);
  assert.equal(catalog.composingSave({...save, ctrlKey:false}),false);
  assert.equal(catalog.composingSave({...save, shiftKey:true}),false);
  assert.equal(catalog.composingSave({...save, code:'KeyA'}),false);
  assert.equal(catalog.matches('SftpSave',save),false);
  assert.equal(catalog.matches('ConsoleEnter', { key: 'Enter', ...imeState }), false);
  assert.equal(catalog.matches('ConsoleBackspace', { key: 'Backspace', ...imeState }), false);
  assert.equal(catalog.userShortcut({ key: 'a', ...imeState }), null);
  for (const [key, action] of [['Ctrl+Tab', 'NextTab'], ['Ctrl+Shift+Tab', 'PreviousTab']]) {
    const event = { ...eventFor(key), ...imeState };
    assert.equal(catalog.terminalTabSwitch(event), action);
    assert.equal(catalog.matches(action, event), false, 'Other editors retain their IME behavior');
    assert.equal(catalog.terminalTabSwitch({ ...event, key: 'Process', code: 'Tab' }), null);
  }
  for (const key of ['Tab', 'Shift+Tab', 'Ctrl+Alt+Tab', 'Ctrl+T', 'Ctrl+Shift+T', 'Ctrl+Enter'])
    assert.equal(catalog.terminalTabSwitch({ ...eventFor(key), ...imeState }), null, key);
}

// Exercise the xterm handler without opening a browser or the application.
const html = fs.readFileSync(path.join(root, 'SerialMonitor.WinUI/Assets/xterm/index.html'), 'utf8');
const messages = [];
context.window = { serialMonitorShortcuts: catalog, chrome: { webview: { postMessage: m => messages.push(m) } } };
vm.runInContext(html.match(/function postSerialTabShortcut\(event\) \{[\s\S]*?\n    \}/)[0], context);
for (const previous of [false, true]) {
  const event = eventFor(previous ? 'Ctrl+Shift+Tab' : 'Ctrl+Tab');
  let prevented = 0, stopped = 0;
  event.preventDefault = () => ++prevented;
  event.stopImmediatePropagation = () => ++stopped;
  assert.equal(context.postSerialTabShortcut(event), true);
  assert.equal(context.postSerialTabShortcut({ ...event, repeat: true }), true);
  assert.equal(prevented, 2);
  assert.equal(stopped, 2);
  assert.equal(messages.length, 1);
  assert.deepEqual({ ...messages.pop() }, { type: 'serialTab', previous });
}
for (const [gesture, action] of [['Ctrl+T', 'new'], ['Ctrl+Shift+T', 'reopen']]) {
  const event = { ...eventFor(gesture), preventDefault() {}, stopImmediatePropagation() {} };
  assert.equal(context.postSerialTabShortcut(event), true);
  assert.equal(context.postSerialTabShortcut({ ...event, repeat: true }), true);
  assert.equal(messages.length, 1);
  assert.deepEqual({ ...messages.pop() }, { type: 'serialTab', action });
}
for (const text of ['Tab', 'Shift+Tab', 'Alt+Tab', 'Ctrl+Alt+Tab'])
  assert.equal(context.postSerialTabShortcut(eventFor(text)), false);

// WinUI records number-row keys as VirtualKey.NumberN even when the layout
// produces punctuation or accented letters. Leave modified keys unchanged.
const numberRows = {
  French: ['à', '&', 'é', '"', "'", '(', '-', 'è', '_', 'ç'],
  Czech: ['é', '+', 'ě', 'š', 'č', 'ř', 'ž', 'ý', 'á', 'í']
};
for (const [layout, characters] of Object.entries(numberRows)) {
  for (const [digit, key] of characters.entries()) {
    const event = { key, code: `Digit${digit}` };
    assert.equal(catalog.userShortcut(event), String(digit), `${layout}: ${event.code}`);
    for (const flag of ['ctrlKey', 'altKey', 'shiftKey', 'metaKey', 'isComposing']) {
      assert.equal(catalog.userShortcut({ ...event, [flag]: true }), null, `${layout}: ${flag} + ${event.code}`);
    }
  }
}

for (let digit = 0; digit < 10; digit++) {
  for (const code of [`Digit${digit}`, `Numpad${digit}`]) {
    assert.equal(catalog.userShortcut({ key: String(digit), code }), String(digit));
  }
}
// A physical position must not reinterpret existing letters, IME/dead keys,
// numpad navigation with NumLock off, or browser zoom shortcuts.
assert.equal(catalog.userShortcut({ key: 'a', code: 'KeyQ' }), 'A');
assert.equal(catalog.userShortcut({ key: 'z', code: 'KeyY' }), 'Z');
assert.equal(catalog.userShortcut({ key: '1', code: 'Digit1', ctrlKey: true }), 'Ctrl+1');
for (const event of [
  { key: '&' }, { key: '&', code: 'Numpad1' },
  { key: 'Dead', code: 'Digit6' }, { key: 'Process', code: 'Digit1' },
  { key: 'Unidentified', code: 'Digit1' }, { key: 'End', code: 'Numpad1' },
  { key: '-', code: 'Digit6', ctrlKey: true },
  { key: '+', code: 'Digit1', ctrlKey: true },
  { key: '@', code: 'Digit2', ctrlKey: true, altKey: true }
]) assert.equal(catalog.userShortcut(event), null, JSON.stringify(event));
assert.equal(catalog.matches('TextNavigation', { key: 'End', code: 'Numpad1' }), true);
assert.equal(catalog.matches('BrowserControls', { key: '-', code: 'Digit6', ctrlKey: true }), true);

const futureDefinitions = JSON.parse(JSON.stringify(context.serialMonitorShortcutDefinitions));
assert.equal(catalog.matches('SftpRename', eventFor('F2')), true);
assert.equal(catalog.userShortcut(eventFor('F2')), 'F2', 'The SSH-only key stays available on serial tabs');
assert.equal(catalog.matches('SftpBack', eventFor('Alt+Left')), true);
assert.equal(catalog.matches('SftpParent', eventFor('Alt+Up')), true);
assert.equal(catalog.matches('SftpRefresh', eventFor('F5')), true);
assert.equal(catalog.matches('SftpWordWrap', eventFor('Alt+Z')), true);
assert.equal(catalog.matches('SftpWordWrap', eventFor('Alt+Shift+Z')), false);
assert.equal(catalog.matches('SftpCommandPalette', eventFor('Ctrl+Shift+P')), true);
assert.equal(catalog.matches('SftpCommandPalette', eventFor('F1')), true);
assert.equal(catalog.matches('SftpCommandPalette', eventFor('Ctrl+Shift+Q')), false);
assert.equal(catalog.matches('SshQuickCommands', eventFor('Ctrl+Shift+P')), true);
for (const key of ['Ctrl+Shift+Q','F1','Ctrl+Q','Ctrl+P'])
  assert.equal(catalog.matches('SshQuickCommands', eventFor(key)), false, key);
for (const gesture of ['Alt+Z','F1']) assert.equal(catalog.userShortcut(eventFor(gesture)), gesture);
futureDefinitions.find(definition => definition.action === 'GoTo').gestures.push('F2');
const future = catalog.createCatalog(futureDefinitions);
assert.equal(catalog.matches('GoTo', eventFor('F2')), false);
assert.equal(future.matches('GoTo', eventFor('F2')), true);
assert.equal(future.userShortcut(eventFor('F2')), null);

const digitDefinitions = JSON.parse(JSON.stringify(context.serialMonitorShortcutDefinitions));
digitDefinitions.find(definition => definition.action === 'GoTo').gestures.push('6');
const digitReserved = catalog.createCatalog(digitDefinitions);
assert.equal(digitReserved.matches('GoTo', { key: '-', code: 'Digit6' }), true);
assert.equal(digitReserved.userShortcut({ key: '-', code: 'Digit6' }), null);

let nativeBindings = 0;
if (process.argv[2]) {
  const bindings = JSON.parse(fs.readFileSync(path.resolve(process.argv[2]), 'utf8'));
  const nativeReserved = new Set();
  for (const binding of bindings) {
    assert.equal(catalog.matches(binding.action, eventFor(binding.gesture)), true, `${binding.action}: ${binding.gesture}`);
    if (!binding.sftpOnly) nativeReserved.add(binding.gesture.toUpperCase());
  }
  assert.deepEqual([...nativeReserved].sort(), [...catalog.reservedKeys].sort(), 'Native and browser reservations must match exactly');
  nativeBindings = bindings.length;
}
console.log(JSON.stringify({ actions: context.serialMonitorShortcutDefinitions.length,
  reservedGestures: catalog.reservedKeys.length, nativeBindings, futureShortcutAutomaticallyReserved: true,
  nonEnglishNumberRows: Object.keys(numberRows) }));

// Rebuild the offline, third-party-only CodeMirror asset with npm ci && npm run build.
// Application commands and the WebView bridge stay in the reviewed sftp-editor.js.
const { buildSync } = require('esbuild');
const fs = require('node:fs');
const path = require('node:path');
const assets = path.resolve(__dirname, '../../SerialMonitor.WinUI/Assets/xterm');
const result = buildSync({
  stdin: { resolveDir: __dirname, contents: [
    'export { EditorState, Compartment } from "@codemirror/state"',
    'export { EditorView, keymap, lineNumbers, highlightActiveLine, highlightActiveLineGutter, drawSelection } from "@codemirror/view"',
    'export { syntaxHighlighting, HighlightStyle, StreamLanguage, bracketMatching } from "@codemirror/language"',
    'export { history, historyKeymap, defaultKeymap, isolateHistory } from "@codemirror/commands"',
    'export { search, SearchQuery, setSearchQuery, openSearchPanel, closeSearchPanel, findNext, findPrevious } from "@codemirror/search"',
    'export { tags } from "@lezer/highlight"',
    'export { json } from "@codemirror/lang-json"',
    'export { properties } from "@codemirror/legacy-modes/mode/properties"',
    'export { shell } from "@codemirror/legacy-modes/mode/shell"'
  ].join(';\n') },
  bundle: true, format: 'iife', globalName: 'CodeMirror', minify: true, write: false,
  metafile: true, target: 'es2022', legalComments: 'inline'
});
const packages = new Set(Object.keys(result.metafile.inputs)
  .map(name => name.match(/^node_modules\/((?:@[^/]+\/)?[^/]+)/)?.[1]).filter(Boolean));
const notices = Array.from(packages).sort().map(name => {
  const root = path.join(__dirname, 'node_modules', name);
  const pkg = JSON.parse(fs.readFileSync(path.join(root, 'package.json'), 'utf8'));
  const license = fs.readFileSync(path.join(root, 'LICENSE'), 'utf8').trim().replace(/[ \t]+$/gm, '');
  return name + ' ' + pkg.version + '\n\n' + license;
});
fs.writeFileSync(path.join(assets, 'codemirror-licenses.txt'), notices.join('\n\n---\n\n') + '\n');
fs.writeFileSync(path.join(assets, 'codemirror.js'), result.outputFiles[0].contents);

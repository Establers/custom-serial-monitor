// Rebuild the offline, third-party-only CodeMirror asset with npm ci && npm run build.
// Application commands and the WebView bridge stay in the reviewed sftp-editor.js.
const { buildSync } = require('esbuild');
const fs = require('node:fs');
const path = require('node:path');
const assets = path.resolve(__dirname, '../../SerialMonitor.WinUI/Assets/xterm');
// Bundle a fixed set of parsers. Opening a remote file never fetches a module.
const streams = {
  clike: ['c', 'cpp', 'java', 'csharp', 'kotlin', 'scala', 'dart', 'objectiveC', 'objectiveCpp', 'shader'],
  javascript: ['javascript', 'typescript', 'json'],
  css: ['sCSS', 'less'], dockerfile: ['dockerFile'], mllike: ['fSharp'],
  powershell: ['powerShell'], sql: ['standardSQL'], gas: ['gas', 'gasArm']
};
for (const mode of ['properties', 'shell', 'python', 'go', 'rust', 'swift', 'ruby', 'perl', 'lua', 'r',
  'julia', 'octave', 'groovy', 'haskell', 'vb', 'xml', 'sass', 'yaml', 'toml', 'cmake', 'nginx', 'protobuf',
  'diff', 'verilog', 'vhdl', 'tcl']) streams[mode] = [mode];
const result = buildSync({
  stdin: { resolveDir: __dirname, contents: [
    'export { EditorState, Compartment, Text } from "@codemirror/state"',
    'export { EditorView, keymap, lineNumbers, highlightActiveLine, highlightActiveLineGutter, drawSelection } from "@codemirror/view"',
    'export { syntaxHighlighting, HighlightStyle, StreamLanguage, bracketMatching } from "@codemirror/language"',
    'export { history, historyKeymap, defaultKeymap, isolateHistory } from "@codemirror/commands"',
    'export { search, SearchQuery, setSearchQuery, openSearchPanel, closeSearchPanel, findNext, findPrevious } from "@codemirror/search"',
    'export { tags } from "@lezer/highlight"',
    'export { jsonLanguage } from "@codemirror/lang-json"',
    'export { javascriptLanguage, jsxLanguage, typescriptLanguage, tsxLanguage } from "@codemirror/lang-javascript"',
    'export { cssLanguage } from "@codemirror/lang-css"',
    'export { htmlLanguage } from "@codemirror/lang-html"',
    'export { markdownLanguage } from "@codemirror/lang-markdown"',
    'export { php } from "@codemirror/lang-php"',
    ...Object.entries(streams).map(([mode, names]) =>
      `import { ${names.join(',')} } from "@codemirror/legacy-modes/mode/${mode}"`),
    `export const streams = { ${Object.values(streams).flat().join(',')} }`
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

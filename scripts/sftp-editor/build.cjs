// Only the editor, editing commands, offline JSON tools and tokenizers. Do not import
// editor.main, language servers, external schemas or extension loaders.
const { buildSync } = require('esbuild');
const fs = require('node:fs');
const path = require('node:path');
const assets = path.resolve(__dirname, '../../SerialMonitor.WinUI/Assets/xterm');
const check = process.argv.includes('--check');
const version = require('./package.json').dependencies['monaco-editor'];
const installed = require('./node_modules/monaco-editor/package.json').version;
if (installed !== version) throw Error('Run npm ci to install the pinned Monaco version ' + version);
// The package's internal paths may change between versions. Resolve them
// only here, and verify every checked-in output when upgrading the package.
const definitions = path.join(__dirname, 'node_modules/monaco-editor/esm/vs/languages/definitions');
const languages = fs.readdirSync(definitions)
  .filter(name => fs.existsSync(path.join(definitions, name, 'register.js'))).sort();
const commands = [
  'anchorSelect/browser/anchorSelect', 'caretOperations/browser/caretOperations', 'caretOperations/browser/transpose',
  'bracketMatching/browser/bracketMatching', 'clipboard/browser/clipboard', 'comment/browser/comment',
  'contextmenu/browser/contextmenu', 'cursorUndo/browser/cursorUndo', 'find/browser/findController', 'folding/browser/folding',
  'format/browser/formatActions', 'gotoError/browser/gotoError', 'hover/browser/hoverContribution',
  'indentation/browser/indentation', 'insertFinalNewLine/browser/insertFinalNewLine',
  'lineSelection/browser/lineSelection', 'linesOperations/browser/linesOperations',
  'multicursor/browser/multicursor', 'readOnlyMessage/browser/contribution', 'smartSelect/browser/smartSelect',
  'stickyScroll/browser/stickyScrollContribution', 'suggest/browser/suggestController', 'tokenization/browser/tokenization',
  'wordHighlighter/browser/wordHighlighter', 'wordOperations/browser/wordOperations',
  'wordPartOperations/browser/wordPartOperations'
];
const common = {
  absWorkingDir: __dirname, bundle: true, minify: true, target: 'es2022', format: 'iife',
  // Keep literal whitespace in the bundled grammars escaped in the output.
  supported: { 'template-literal': false },
  legalComments: 'inline', loader: { '.ttf': 'dataurl' }, metafile: true, write: false
};
const main = buildSync({
  ...common, globalName: 'Monaco',
  stdin: { resolveDir: __dirname, contents: [
    'if (location.search === "?ko") require("monaco-editor/nls/lang/ko")',
    'const api = require("monaco-editor/editor/editor.api")',
    'require("monaco-editor/editor/browser/coreCommands")',
    'require("monaco-editor/editor/standalone/browser/quickAccess/standaloneCommandsQuickAccess")',
    'require("monaco-editor/editor/standalone/browser/quickAccess/standaloneGotoSymbolQuickAccess")',
    'const {StandaloneServices} = require("monaco-editor/editor/standalone/browser/standaloneServices")',
    'const {IQuickInputService} = require("./node_modules/monaco-editor/esm/vs/platform/quickinput/common/quickInput.js")',
    'const pick = (items, options) => StandaloneServices.get(IQuickInputService).pick(items,options)',
    'require("./node_modules/monaco-editor/esm/vs/base/browser/ui/codicons/codicon/codicon.css")',
    'require("./node_modules/monaco-editor/esm/vs/base/browser/ui/codicons/codicon/codicon-modifiers.css")',
    ...commands.map(name => 'require("monaco-editor/editor/contrib/' + name + '")'),
    ...languages.map(name => 'require("monaco-editor/languages/definitions/' + name + '/register")'),
    'const {createTokenizationSupport} = require("monaco-editor/languages/features/json/tokenization")',
    'for (const [id,extensions] of [["json",[".json"]],["jsonc",[".jsonc"]],["jsonl",[".jsonl",".ndjson"]]]) { api.languages.register({id,extensions,aliases:[id.toUpperCase()]}); api.languages.setTokensProvider(id, createTokenizationSupport(true)) }',
    'const {DocumentFormattingEditProvider, DocumentRangeFormattingEditProvider, DocumentSymbolAdapter} = require("monaco-editor/languages/features/common/lspLanguageFeatures")',
    'module.exports = {...api, pick, DocumentFormattingEditProvider, DocumentRangeFormattingEditProvider, DocumentSymbolAdapter}'
  ].join(';\n') }, outfile: path.join(assets, 'monaco.js')
});
const worker = buildSync({ ...common, outdir: assets, entryPoints: {
  'monaco-worker':'node_modules/monaco-editor/esm/vs/editor/editor.worker.js',
  'monaco-json-worker':'node_modules/monaco-editor/esm/vs/languages/features/json/json.worker.js'
} });
const packages = new Set([main, worker].flatMap(bundle => Object.keys(bundle.metafile.inputs)
  .map(file => file.match(/^node_modules\/((?:@[^/]+\/)?[^/]+)/)?.[1]).filter(Boolean)));
const notices = [];
for (const name of [...packages].sort()) {
  const folder = path.join(__dirname, 'node_modules', name);
  const pkg = JSON.parse(fs.readFileSync(path.join(folder, 'package.json'), 'utf8'));
  const files = fs.readdirSync(folder).filter(f => /^(license|thirdpartynotices)(\.txt|\.md)?$/i.test(f));
  if (!files.length) throw Error('Missing license for ' + name);
  notices.push(name + ' ' + pkg.version, ...files.map(f =>
    fs.readFileSync(path.join(folder, f), 'utf8').replace(/\r\n?/g, '\n').replace(/[ \t]+$/gm, '').trim()));
}
const outputs = [...main.outputFiles, ...worker.outputFiles,
  {path:path.join(assets,'monaco-licenses.txt'), text:notices.join('\n\n') + '\n'}];
const lf = text => text.replace(/\r\n/g, '\n');
for (const file of outputs) {
  if (!check) fs.writeFileSync(file.path, file.text);
  else if (!fs.existsSync(file.path) || lf(fs.readFileSync(file.path,'utf8')) !== lf(file.text))
    throw Error('Run npm run build to refresh ' + path.basename(file.path));
}
console.log('Monaco ' + installed + (check ? ' verified' : ' built') + ' / ' + outputs.length + ' assets');

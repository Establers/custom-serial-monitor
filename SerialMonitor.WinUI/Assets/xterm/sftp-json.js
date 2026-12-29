'use strict';

// Only Monaco's offline validation, formatting and outline. Keep large files
// and partial log pages out of the JSON parser, including its worker mirror.
function installJsonTools(editor, status, labels, current) {
  const api = Monaco.editor;
  const workers = new Map();
  const eligible = model => model && !model.isDisposed() && model === current()?.model && !current().readOnly &&
    workers.has(model.getLanguageId()) && model.getValueLength() <= 1024 * 1024;
  const skip = {format:async () => [],findDocumentSymbols:async () => []};
  for (const id of ['json','jsonc']) {
    Monaco.languages.setLanguageConfiguration(id,{
      brackets:[['{','}'],['[',']']],
      autoClosingPairs:[['{','}'],['[',']'],['"','"']].map(([open,close]) => ({open,close,notIn:['string']})),
      comments:id === 'jsonc' ? {lineComment:'//',blockComment:['/*','*/']} : undefined
    });
    const state = {};
    workers.set(id,state);
    const sync = resource => {
      if (!eligible(api.getModel(resource))) return Promise.resolve(skip);
      if (!state.client) {
        const worker = new Worker('monaco-json-worker.js');
        // Same handshake as Monaco's worker manager, using our packaged URL.
        worker.postMessage('ignore');
        const policy = id === 'json' ? 'error' : 'ignore';
        worker.postMessage({languageId:id, enableSchemaRequest:false, languageSettings:{
          validate:true, comments:policy, trailingCommas:policy, schemaRequest:'ignore', schemaValidation:'ignore'
        }});
        state.client = api.createWebWorker({worker:Promise.resolve(worker)});
      }
      clearTimeout(state.idle);
      state.idle = setTimeout(() => { state.client.dispose(); state.client = null; },120000);
      return state.client.withSyncedResources([resource]);
    };
    state.sync = sync;
    Monaco.languages.registerDocumentFormattingEditProvider(id,new Monaco.DocumentFormattingEditProvider(sync));
    Monaco.languages.registerDocumentRangeFormattingEditProvider(id,new Monaco.DocumentRangeFormattingEditProvider(sync));
    Monaco.languages.registerDocumentSymbolProvider(id,new Monaco.DocumentSymbolAdapter(sync));
  }

  let timer, generation = 0;
  function schedule() {
    clearTimeout(timer);
    const request = ++generation;
    const model = editor.getModel();
    status.hidden = true;
    if (!model) return;
    const id = model.getLanguageId();
    if (!eligible(model)) {
      if (api.getModelMarkers({resource:model.uri,owner:'sftp-json',take:1}).length)
        api.setModelMarkers(model,'sftp-json',[]);
      if (workers.has(id)) {
        status.textContent = 'JSON –';
        status.title = labels.jsonLimit;
        status.disabled = true;
        status.hidden = false;
      }
      return;
    }
    timer = setTimeout(async () => {
      const current = () => request === generation && editor.getModel() === model && !model.isDisposed();
      try {
        const worker = await workers.get(id).sync(model.uri);
        if (!current()) return;
        const errors = await worker.doValidation(model.uri.toString());
        if (!current()) return;
        const markers = errors.slice(0,200).map(({range:{start,end},message,severity}) => ({
          severity:severity === 1 ? Monaco.MarkerSeverity.Error : Monaco.MarkerSeverity.Warning, message,
          startLineNumber:start.line+1, startColumn:start.character+1, endLineNumber:end.line+1, endColumn:end.character+1
        }));
        api.setModelMarkers(model,'sftp-json',markers);
        if (!markers.length) return;
        status.textContent = '⚠ ' + (errors.length > 200 ? '200+' : markers.length);
        status.title = labels.problem + ' · ' + markers[0].message;
        status.disabled = false;
      } catch {
        if (!current()) return;
        api.setModelMarkers(model,'sftp-json',[]);
        status.textContent = 'JSON !';
        status.title = labels.jsonFailed;
        status.disabled = true;
      }
      status.hidden = false;
    },350);
  }
  status.addEventListener('click', () => {
    editor.focus();
    editor.trigger('sftp','editor.action.marker.next');
  });
  editor.onDidChangeModel(schedule);
  editor.onDidChangeModelLanguage(schedule);
  editor.onDidChangeModelContent(schedule);
}

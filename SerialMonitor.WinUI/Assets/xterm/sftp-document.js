'use strict';

// One document owns exactly one Monaco model. The editor can switch models
// without copying text or losing the native undo stack.
class SftpDocument {
  static utf8 = new TextEncoder();

  constructor(data, notify) {
    const {id, name, text, readOnly, limit, crlf, bom, bytes, labels, format, lang, transfer} = data;
    this.id = id;
    this.name = name;
    this.notify = (type, value) => notify(type, id, {value});
    this.readOnly = !!readOnly;
    this.labels = labels;
    this.lang = lang;
    this.viewState = transfer?.viewState;
    this.dirty = this.locked = this.limited = this.composing = this.reverting = false;
    this.original = readOnly ? null : text;
    this.crlf = crlf;
    this.budget = limit - (bom ? 3 : 0);
    this.ceiling = bytes - (bom ? 3 : 0);

    const uri = Monaco.Uri.from({scheme:'inmemory',authority:String(id),path:'/' + name});
    const model = this.model = Monaco.editor.createModel(text, SftpDocument.languageHint(data), uri);
    // Without a newline Monaco uses the OS default. Keep the model LF;
    // RemoteTextFile.Encode applies the file's original line endings on save.
    model.setEOL(Monaco.editor.EndOfLineSequence.LF);
    const language = model.getLanguageId();
    const title = language === 'plaintext' ? 'TXT' :
      (Monaco.languages.getLanguages().find(item => item.id === language)?.aliases?.[0] || language);
    this.format = title + '   ·   ' + format;
    // The host removed the actual BOM. A second leading U+FEFF is content.
    if (text.startsWith('\uFEFF')) model.applyEdits([{ range:new Monaco.Range(1,1,1,1), text:'\uFEFF' }]);
    model.updateOptions({trimAutoWhitespace:false});
    if (readOnly) return;
    this.savedVersion = model.getAlternativeVersionId();
    this.remember();
    model.onDidChangeContent(event => this.checkSize(event));
    if (transfer?.draft != null && transfer.draft !== text) {
      // Splitting creates a new runtime. Keep the on-disk baseline as the
      // first undo stop, even if the transferred draft is empty.
      model.pushEditOperations(null,[{range:model.getFullModelRange(), text:transfer.draft}],()=>null);
      model.pushStackElement();
    }
  }

  get blocked() { return this.readOnly || this.locked || !!this.moving; }
  get redoRejected() { return this.rejectedRedoAt != null && this.rejectedRedoAt === this.acceptedVersion; }

  get contentBytes() {
    return SftpDocument.utf8.encode(this.model.getValue()).length +
      (this.crlf ? this.model.getLineCount() - 1 : 0);
  }

  // Reject the clipboard event before Monaco creates an undo entry. A
  // post-edit undo alone would discard existing redo and keep the paste alive.
  acceptsInsertion(text, selections, spread = false) {
    if (this.blocked || this.reverting || this.composing) return false;
    const copies = selections.length;
    if (this.ceiling + text.length * 3 * copies <= this.budget) return true;
    // Monaco may step over an auto-closed pair without inserting any bytes.
    // Let it decide; checkSize still validates any real change.
    if (!spread && text.length === 1 && ")]}'\"`".includes(text) &&
        selections.every(s => s.isEmpty() && this.model.getLineContent(s.startLineNumber)[s.startColumn-1] === text))
      return true;

    // Even CRLF normalization and distributing one line per cursor cannot
    // bring this much clipboard data under the file limit.
    if (text.length > (this.budget + copies) * 2) return this.rejectSize();
    const normalized = text.replace(/\r\n?/g, '\n');
    const lineBreaks = value => {
      let count = 0;
      for (let i = value.indexOf('\n'); i >= 0; i = value.indexOf('\n',i + 1)) count++;
      return count;
    };
    const breaks = lineBreaks(normalized);
    const encoded = SftpDocument.utf8.encode(normalized).length;
    let inserted = (encoded + (this.crlf ? breaks : 0)) * copies;
    // Monaco's default multiCursorPaste is 'spread'. Only the content
    // between separators is inserted when the line and cursor counts match.
    if (spread && copies > 1) {
      const rows = breaks + (normalized.endsWith('\n') ? 0 : 1);
      if (rows === copies) inserted = encoded - breaks;
    }
    if (inserted > this.budget) return this.rejectSize();
    let next = this.contentBytes + inserted;
    for (const range of selections) {
      next -= SftpDocument.utf8.encode(this.model.getValueInRange(range)).length;
      if (this.crlf) next -= range.endLineNumber - range.startLineNumber;
    }
    return next <= this.budget || this.rejectSize();
  }

  rejectSize() {
    if (!this.limited) this.notify('limit', this.limited = true);
    return false;
  }

  remember() {
    this.acceptedVersion = this.model.getAlternativeVersionId();
    // A snapshot references Monaco's immutable pieces, not a flattened copy
    // of the whole document on each keystroke.
    this.accepted = this.model.createSnapshot();
  }

  markDirty() {
    const m = this.model;
    const changed = m.getAlternativeVersionId() !== this.savedVersion &&
      (m.getValueLength() !== this.original.length || m.getValue() !== this.original);
    if (this.dirty !== changed) this.notify('dirty', this.dirty = changed);
  }

  async reject() {
    if (this.model.isDisposed()) return;
    try { await this.model.undo(); } catch { /* A command may share an undo entry. */ }
    if (this.model.isDisposed()) return;
    // Non-clipboard commands and IME can bypass preflight. Once undone,
    // drop the rejected redo payload if there is no older undo to preserve.
    if (this.model.getAlternativeVersionId() !== this.acceptedVersion ||
        (!this.model.canUndo() && this.model.canRedo())) {
      const parts = [];
      for (let chunk; (chunk = this.accepted.read()) !== null;) parts.push(chunk);
      // setValue resets selections. Restore only the view still displaying
      // this model; the user may have switched tabs while undo completed.
      const view = Monaco.editor.getEditors().find(editor => editor.getModel() === this.model);
      const state = view?.saveViewState();
      const text = parts.join('');
      this.model.setValue(text.startsWith('\uFEFF') ? '\uFEFF' + text : text);
      // setValue creates a new buffer and infers its line ending again.
      this.model.setEOL(Monaco.editor.EndOfLineSequence.LF);
      if (state) view.restoreViewState(state);
      this.remember();
    } else {
      // Monaco cannot clear just one redo entry. Keep prior undo history and
      // skip redo only at the version immediately before the rejected edit.
      this.rejectedRedoAt = this.acceptedVersion;
    }
    this.reverting = false;
  }

  checkSize(event) {
    if (this.readOnly || this.composing || this.reverting || this.model.isDisposed()) return;
    // Each inserted UTF-16 unit costs at most three bytes (including CRLF).
    // Only encode near the limit, or if we don't have a complete change set.
    let next = event && Number.isSafeInteger(this.ceiling)
      ? event.changes.reduce((sum,c) => sum + c.text.length * 3 - c.rangeLength, this.ceiling)
      : this.model.getValueLength() * 3;
    if (next >= this.budget - 64) next = this.contentBytes;
    if (next > this.budget) {
      this.reverting = true;
      this.rejectSize();
      queueMicrotask(() => this.reject().catch(() => this.notify('failed')));
      return;
    }
    if (next >= this.budget - 64) this.model.pushStackElement();
    if (!event?.isUndoing && !event?.isRedoing) this.rejectedRedoAt = null;
    this.ceiling = next;
    this.remember();
    if (this.limited) this.notify('limit', this.limited = false);
    this.markDirty();
  }

  finish(saved) {
    if (saved) {
      this.original = this.model.getValue();
      this.savedVersion = this.model.getAlternativeVersionId();
      this.model.pushStackElement();
      this.markDirty();
    }
    this.locked = false;
  }

  // Monaco detects extensions, special filenames and first-line markers.
  // Only fill gaps for common shell startup files and extensionless scripts.
  static languageHint({plainText, name, text}) {
    if (plainText) return 'plaintext';
    if (/^\.(?:bashrc|zshrc|profile|bash_profile)$|\.(?:zsh|ksh)$/i.test(name)) return 'shell';
    if (/^(?:Dockerfile\..+|Containerfile)$/i.test(name)) return 'dockerfile';
    if (/\.(?:ino|inl|ipp)$/i.test(name)) return 'cpp';
    if (/\.(?:cfg|conf|service|timer|env)$/i.test(name)) return 'ini';
    if (name.includes('.') || !text.startsWith('#!')) return undefined;
    const first = text.slice(2,258).split(/[\r\n]/,1)[0].trim().split(/\s+/);
    let command = first.shift().split('/').pop();
    if (command === 'env') command = first.find(s => !s.startsWith('-') && !s.includes('='));
    if (/^(?:sh|bash|dash|ksh|zsh)$/.test(command)) return 'shell';
    if (/^python(?:[23](?:\.\d+)?)?$/.test(command)) return 'python';
    if (/^node(?:js)?$/.test(command)) return 'javascript';
    if (command === 'pwsh') return 'powershell';
    if (['ruby','perl','lua','php'].includes(command)) return command;
    return undefined;
  }
}

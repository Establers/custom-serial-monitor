'use strict';

// One document owns exactly one Monaco model. The editor can switch models
// without copying text or losing the native undo stack.
class SftpDocument {
  static utf8 = new TextEncoder();

  constructor(data, notify, previousDisplay) {
    const {id, name, text, readOnly, limit, crlf, labels, lang, transfer} = data;
    this.id = id;
    this.name = name;
    this.notify = (type, value) => notify(type, id, {value});
    this.readOnly = !!readOnly;
    this.online = data.online !== false;
    this.labels = labels;
    this.lang = lang;
    this.viewState = transfer?.viewState;
    // Monaco saves selection and scrolling, but its display options belong to
    // the shared editor. Keep these choices for the lifetime of this tab only.
    this.display = transfer?.display ?? previousDisplay ?? {wordWrap:false, minimap:false, whitespace:false};
    this.dirty = this.locked = this.limited = this.composing = false;
    this.savedCrlf = !!crlf;
    this.limit = limit;
    this.setEncoding(data);

    const uri = Monaco.Uri.from({scheme:'inmemory',authority:String(id),path:'/' + name});
    const model = this.model = Monaco.editor.createModel(text, SftpDocument.languageHint(data), uri);
    // Keep Monaco's native EOL in sync with the file. Only the SFTP bridge
    // uses LF-normalized text so a single-line file can keep its preference.
    model.setEOL(this.savedCrlf ? Monaco.editor.EndOfLineSequence.CRLF : Monaco.editor.EndOfLineSequence.LF);
    this.defaultLanguage = model.getLanguageId();
    if (this.display.language) this.setLanguage(this.display.language);
    // The host removed the actual BOM. A second leading U+FEFF is content.
    if (text.startsWith('\uFEFF')) model.applyEdits([{ range:new Monaco.Range(1,1,1,1), text:'\uFEFF' }]);
    model.updateOptions({trimAutoWhitespace:false, ...this.display.indent});
    model.onDidChangeOptions(() => {
      const {tabSize,insertSpaces,indentSize} = model.getOptions();
      this.display.indent = {tabSize,insertSpaces,indentSize};
    });
    if (readOnly) return;
    // Compare in the model's native EOL. Converting a whole CRLF document
    // to LF on every same-length edit would allocate on the typing path.
    this.original = this.savedCrlf ? model.getValue() : text;
    this.savedVersion = model.getAlternativeVersionId();
    if (transfer?.draft != null) {
      this.limited = null;
      // Redo computes edit offsets before changing EOL. Keep a conversion
      // separate from text edits so both use the correct coordinate system.
      if (transfer.crlf !== this.savedCrlf) this.changeEol(transfer.crlf);
      if (transfer.draft !== text)
        model.pushEditOperations(null,[{range:model.getFullModelRange(), text:transfer.draft}],()=>null);
      model.pushStackElement();
      this.markDirty();
    }
    if (this.dirty) this.checkSize();
    model.onDidChangeContent(() => {
      this.markDirty();
      this.checkSize();
    });
    model.onWillDispose(() => {
      clearTimeout(this.sizeTimer);
      clearTimeout(this.dirtyTimer);
    });
  }

  get blocked() { return this.readOnly || this.locked || !!this.moving; }
  get language() {
    const id = this.model.getLanguageId();
    return id === 'plaintext' ? 'TXT' :
      (Monaco.languages.getLanguages().find(item => item.id === id)?.aliases?.[0] || id);
  }

  setLanguage(id) {
    this.display.language = id;
    Monaco.editor.setModelLanguage(this.model, id || this.defaultLanguage);
  }

  get sticky() {
    const id = this.model.getLanguageId();
    return this.display.sticky ?? (!this.readOnly && id !== 'plaintext' && id !== 'jsonl' &&
      this.model.getValueLength() <= 1024 * 1024);
  }

  get displayOptions() {
    return {
      wordWrap:this.display.wordWrap ? 'on' : 'off',
      stickyScroll:{enabled:this.sticky,maxLineCount:3,scrollWithEditor:false,defaultModel:'foldingProviderModel'},
      guides:{bracketPairs:this.display.bracketGuides ?? true},
      minimap:{enabled:this.display.minimap},
      renderWhitespace:this.display.whitespace ? 'all' : 'selection'
    };
  }
  get crlf() { return this.model.getEOL() === '\r\n'; }
  get text() { return this.model.getValue(Monaco.editor.EndOfLinePreference.LF); }

  changeEol(crlf) {
    this.model.pushStackElement();
    this.model.pushEOL(crlf ? Monaco.editor.EndOfLineSequence.CRLF : Monaco.editor.EndOfLineSequence.LF);
    this.model.pushStackElement();
  }

  setEncoding({codePage = 65001, bom, format}) {
    this.codePage = codePage;
    this.utf16 = codePage === 1200 || codePage === 1201;
    this.budget = this.limit - (bom ? (this.utf16 ? 2 : 3) : 0);
    this.format = format;
  }

  markDirty(now = false) {
    clearTimeout(this.dirtyTimer);
    const m = this.model;
    let changed = this.crlf !== this.savedCrlf || m.getValueLength() !== this.original.length;
    if (!changed && m.getAlternativeVersionId() !== this.savedVersion) {
      // Mark immediately, then check a possible manual revert once typing stops.
      if (!now && this.original.length > 256 * 1024) {
        changed = true;
        this.dirtyTimer = setTimeout(() => this.markDirty(true), 200);
      } else changed = m.getValue() !== this.original;
    }
    if (this.dirty !== changed) this.notify('dirty', this.dirty = changed);
    if (now && !changed) this.checkSize();
  }

  // Monaco includes the selected line endings in both length and value.
  // C# checks the encoded upload size and representability before writing.
  checkSize(now = false) {
    clearTimeout(this.sizeTimer);
    const length = this.model.getValueLength();
    let bytes = length * (this.utf16 ? 2 : 1);
    // Undo to the saved text is always safe, even just before a tab split.
    const maxWidth = this.codePage === 65001 ? 3 : this.codePage === 949 ? 2 : 1;
    if (this.dirty && !this.utf16 && bytes <= this.budget && length * maxWidth > this.budget) {
      if (!now) {
        this.sizeTimer = setTimeout(() => this.checkSize(true), 200);
        return;
      }
      const text = this.model.getValue();
      if (this.codePage === 949) {
        // Each supported non-ASCII character in CP949 takes one extra byte.
        for (let i = 0; i < text.length && bytes <= this.budget; i++)
          if (text.charCodeAt(i) > 127) bytes++;
      } else if (this.codePage === 65001) bytes = SftpDocument.utf8.encode(text).length;
    }
    const limited = this.dirty && bytes > this.budget;
    if (this.limited !== limited) this.notify('limit', this.limited = limited);
    return limited;
  }

  finish(saved, encoding) {
    if (saved) {
      if (encoding) this.setEncoding(encoding);
      this.original = this.model.getValue();
      this.savedCrlf = this.crlf;
      this.savedVersion = this.model.getAlternativeVersionId();
      this.model.pushStackElement();
      this.markDirty();
      this.checkSize();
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

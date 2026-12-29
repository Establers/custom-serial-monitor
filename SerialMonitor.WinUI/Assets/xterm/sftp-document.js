'use strict';

// One document owns exactly one Monaco model. The editor can switch models
// without copying text or losing the native undo stack.
class SftpDocument {
  static utf8 = new TextEncoder();

  constructor(data, notify) {
    const {id, name, text, readOnly, limit, crlf, bom, labels, format, lang, transfer} = data;
    this.id = id;
    this.name = name;
    this.notify = (type, value) => notify(type, id, {value});
    this.readOnly = !!readOnly;
    this.labels = labels;
    this.lang = lang;
    this.viewState = transfer?.viewState;
    this.dirty = this.locked = this.limited = this.composing = false;
    this.original = readOnly ? null : text;
    this.crlf = crlf;
    this.utf16 = data.codePage === 1200 || data.codePage === 1201;
    this.korean = data.codePage === 949;
    this.budget = limit - (bom ? (this.utf16 ? 2 : 3) : 0);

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
    model.onDidChangeContent(() => {
      this.markDirty();
      this.checkSize();
    });
    model.onWillDispose(() => clearTimeout(this.sizeTimer));
    if (transfer?.draft != null && transfer.draft !== text) {
      // Splitting creates a new runtime. Keep the on-disk baseline as the
      // first undo stop, even if the transferred draft is empty.
      this.limited = null; // The source may have had a pending size check.
      model.pushEditOperations(null,[{range:model.getFullModelRange(), text:transfer.draft}],()=>null);
      model.pushStackElement();
    }
  }

  get blocked() { return this.readOnly || this.locked || !!this.moving; }

  markDirty() {
    const m = this.model;
    const changed = m.getAlternativeVersionId() !== this.savedVersion &&
      (m.getValueLength() !== this.original.length || m.getValue() !== this.original);
    if (this.dirty !== changed) this.notify('dirty', this.dirty = changed);
  }

  // Count normalized line endings in the original encoding. C# validates
  // representability and the actual upload size before any remote write.
  checkSize(now = false) {
    clearTimeout(this.sizeTimer);
    const length = this.model.getValueLength();
    const extra = this.crlf ? this.model.getLineCount() - 1 : 0;
    let bytes = (length + extra) * (this.utf16 ? 2 : 1);
    // Undo to the saved text is always safe, even just before a tab split.
    if (this.dirty && !this.utf16 && bytes <= this.budget && length * (this.korean ? 2 : 3) > this.budget) {
      if (!now) {
        this.sizeTimer = setTimeout(() => this.checkSize(true), 200);
        return;
      }
      const text = this.model.getValue();
      if (this.korean) {
        // Each supported non-ASCII character in CP949 takes one extra byte.
        for (let i = 0; i < text.length && bytes <= this.budget; i++)
          if (text.charCodeAt(i) > 127) bytes++;
      } else bytes = SftpDocument.utf8.encode(text).length + extra;
    }
    const limited = bytes > this.budget;
    if (this.limited !== limited) this.notify('limit', this.limited = limited);
    return limited;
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

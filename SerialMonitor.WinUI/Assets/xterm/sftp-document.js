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
    this.savedCrlf = !!crlf;
    this.utf16 = data.codePage === 1200 || data.codePage === 1201;
    this.korean = data.codePage === 949;
    this.budget = limit - (bom ? (this.utf16 ? 2 : 3) : 0);

    const uri = Monaco.Uri.from({scheme:'inmemory',authority:String(id),path:'/' + name});
    const model = this.model = Monaco.editor.createModel(text, SftpDocument.languageHint(data), uri);
    // Keep Monaco's native EOL in sync with the file. Only the SFTP bridge
    // uses LF-normalized text so a single-line file can keep its preference.
    model.setEOL(this.savedCrlf ? Monaco.editor.EndOfLineSequence.CRLF : Monaco.editor.EndOfLineSequence.LF);
    const language = model.getLanguageId();
    const title = language === 'plaintext' ? 'TXT' :
      (Monaco.languages.getLanguages().find(item => item.id === language)?.aliases?.[0] || language);
    this.language = title;
    this.format = format;
    // The host removed the actual BOM. A second leading U+FEFF is content.
    if (text.startsWith('\uFEFF')) model.applyEdits([{ range:new Monaco.Range(1,1,1,1), text:'\uFEFF' }]);
    model.updateOptions({trimAutoWhitespace:false});
    if (readOnly) return;
    // Compare in the model's native EOL. Converting a whole CRLF document
    // to LF on every same-length edit would allocate on the typing path.
    this.original = this.savedCrlf ? model.getValue() : text;
    this.savedVersion = model.getAlternativeVersionId();
    if (transfer?.draft != null) {
      this.limited = null;
      // Keep the disk contents as the first undo stop in the new surface.
      if (transfer.crlf !== this.savedCrlf) model.pushEOL(transfer.crlf
        ? Monaco.editor.EndOfLineSequence.CRLF : Monaco.editor.EndOfLineSequence.LF);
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
    model.onWillDispose(() => clearTimeout(this.sizeTimer));
  }

  get blocked() { return this.readOnly || this.locked || !!this.moving; }
  get crlf() { return this.model.getEOL() === '\r\n'; }
  get text() { return this.model.getValue(Monaco.editor.EndOfLinePreference.LF); }

  markDirty() {
    const m = this.model;
    const changed = m.getAlternativeVersionId() !== this.savedVersion &&
      (this.crlf !== this.savedCrlf || m.getValueLength() !== this.original.length || m.getValue() !== this.original);
    if (this.dirty !== changed) this.notify('dirty', this.dirty = changed);
  }

  // Monaco includes the selected line endings in both length and value.
  // C# checks the encoded upload size and representability before writing.
  checkSize(now = false) {
    clearTimeout(this.sizeTimer);
    const length = this.model.getValueLength();
    let bytes = length * (this.utf16 ? 2 : 1);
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
      } else bytes = SftpDocument.utf8.encode(text).length;
    }
    const limited = bytes > this.budget;
    if (this.limited !== limited) this.notify('limit', this.limited = limited);
    return limited;
  }

  finish(saved) {
    if (saved) {
      this.original = this.model.getValue();
      this.savedCrlf = this.crlf;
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

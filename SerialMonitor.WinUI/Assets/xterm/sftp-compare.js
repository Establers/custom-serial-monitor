'use strict';

// The right pane shares the live model but is read-only. Only an explicit
// restore against the saved baseline edits it, through the normal undo stack.
class SftpComparison {
  constructor(editor, labels) {
    this.editor = editor;
    this.labels = labels;
    this.panel = document.querySelector('#comparison');
    this.host = document.querySelector('#diff');
    this.observer = new ResizeObserver(() => {
      if (!this.diff) return;
      this.diff.layout();
      this.arrange();
    });
    this.status = document.querySelector('#diff-count');
    this.previous = document.querySelector('#prev-change');
    this.next = document.querySelector('#next-change');
    this.restore = document.querySelector('#restore-change');
    this.layout = document.querySelector('#diff-layout');
    const close = document.querySelector('#close-diff');
    this.previous.title = labels.previous;
    this.next.title = labels.next;
    this.restore.textContent = labels.restore;
    this.restore.title = labels.restoreHint;
    close.title = labels.close + ' (Esc)';
    for (const button of [close,this.previous,this.next]) button.setAttribute('aria-label',button.title);
    this.previous.onclick = () => this.move(-1);
    this.next.onclick = () => this.move(1);
    this.restore.onclick = () => this.revert();
    close.onclick = () => this.close(true);
    this.layout.onclick = () => {
      this.preferSide = !this.preferSide;
      this.arrange();
    };
  }

  arrange() {
    const narrow = this.panel.clientWidth < 640;
    this.layout.hidden = narrow;
    const side = !narrow && this.preferSide;
    if (this.side === side) return;
    this.side = side;
    this.diff?.updateOptions({renderSideBySide:side});
    this.layout.textContent = side ? this.labels.inline : this.labels.side;
  }

  open(doc, other) {
    if (doc.blocked || doc.composing) return;
    this.close();
    this.doc = doc;
    const source = other?.text ?? doc.original;
    const leftEol = other?.crlf ?? doc.savedCrlf;
    const format = (encoding, crlf) => encoding + ' ' + (crlf ? 'CRLF' : 'LF');
    const a = format(other?.format ?? doc.format,leftEol), b = format(doc.format,doc.crlf);
    const title = document.querySelector('#diff-label');
    title.textContent = (other?.label || this.labels.saved) + (a === b ? '' : ' (' + a + ')') +
      '  ↔  ' + this.labels.current + (a === b ? '' : ' (' + b + ')');
    title.title = title.textContent;
    this.restore.hidden = !!other;
    this.editor.trigger('sftp','closeFindWidget');
    document.querySelector('main').inert = document.querySelector('footer').inert = true;
    this.panel.hidden = false;
    this.preferSide = true;
    this.arrange();
    this.changes = null;
    this.index = 0;
    this.update();
    try {
      this.original = Monaco.editor.createModel(source, doc.model.getLanguageId());
      if (source.startsWith('\uFEFF'))
        this.original.applyEdits([{range:new Monaco.Range(1,1,1,1), text:'\uFEFF'}]);
      this.original.setEOL(leftEol ? Monaco.editor.EndOfLineSequence.CRLF : Monaco.editor.EndOfLineSequence.LF);
      const {fontFamily,fontSize,lineHeight} = this.editor.getRawOptions();
      // The standalone picker uses hover services installed by the last
      // editor created. Reuse one widget per surface, releasing both models
      // on close so a later palette never references a disposed service.
      const options = {
        automaticLayout:false, readOnly:true, originalEditable:false, renderSideBySide:this.side,
        useInlineViewWhenSpaceIsLimited:false, ignoreTrimWhitespace:false, maxComputationTime:3000,
        maxFileSize:16, renderMarginRevertIcon:false, renderGutterMenu:false, contextmenu:false,
        minimap:{enabled:false}, stickyScroll:{enabled:false}, links:false, dragAndDrop:false,
        fontFamily,fontSize,lineHeight,fontLigatures:false,scrollBeyondLastLine:false,
        wordWrap:doc.displayOptions.wordWrap, maxTokenizationLineLength:2000, unusualLineTerminators:'off'
      };
      if (!this.widget) this.widget = Monaco.editor.createDiffEditor(this.host,options);
      else this.widget.updateOptions(options);
      this.diff = this.widget;
      this.diff.layout();
      this.observer.observe(this.host);
      const original = this.original;
      this.subscription = this.diff.onDidUpdateDiff(() => {
        if (this.original !== original || this.doc !== doc || doc.model.isDisposed()) return;
        const result = this.diff.getDiffComputationResult();
        if (!result) return;
        clearTimeout(this.deadline);
        if (result.quitEarly) return this.failed(this.labels.incomplete);
        this.changes = result.changes;
        this.version = doc.model.getVersionId();
        this.index = Math.min(this.index, Math.max(0,this.changes.length-1));
        this.move(0);
      });
      this.begin();
      this.viewModel = this.diff.createViewModel({original,modified:doc.model});
      this.diff.setModel(this.viewModel);
      this.diff.getModifiedEditor().focus();
    } catch {
      this.failed(this.labels.failed);
    }
  }

  begin() {
    this.changes = null;
    this.update();
    clearTimeout(this.deadline);
    this.deadline = setTimeout(() => this.failed(this.labels.incomplete),6000);
  }

  failed(message) {
    clearTimeout(this.deadline);
    this.subscription?.dispose();
    this.changes = null;
    this.update();
    this.status.textContent = message + ' · ' + this.labels.retry;
  }

  move(delta) {
    const n = this.changes?.length;
    if (n) {
      this.index = (this.index + delta + n) % n;
      const change = this.changes[this.index];
      const right = this.diff.getModifiedEditor();
      const line = Math.max(1,change.modifiedStartLineNumber);
      right.revealLineInCenter(line);
      const end = change.modifiedEndLineNumber || line;
      this.highlight ??= right.createDecorationsCollection();
      this.highlight.set([{range:new Monaco.Range(line,1,end,1),
        options:{isWholeLine:true,className:'sftp-selected-change'}}]);
      this.restore.textContent = change.modifiedEndLineNumber ?
        this.labels.restoreLines(line === end ? line : line + '–' + end) : this.labels.restoreDeletion;
    }
    this.update();
  }

  update() {
    const n = this.changes?.length;
    if (!n) {
      this.highlight?.clear();
      this.restore.textContent = this.labels.restore;
    }
    this.status.textContent = !this.changes ? '…' : n ? this.labels.change + ' ' + (this.index + 1) + ' / ' + n : this.labels.same;
    this.previous.disabled = this.next.disabled = !n || n < 2;
    this.restore.disabled = !n;
    this.layout.textContent = this.side ? this.labels.inline : this.labels.side;
  }

  // Monaco represents an empty side by the preceding line and an end of 0.
  // Include one adjacent line break for insertions and deletions, even at EOF.
  static range(model, start, end, preceding) {
    const first = end ? start : start + 1;
    const col = line => model.getLineMaxColumn(line);
    if (preceding)
      return new Monaco.Range(first-1,col(first-1),end || start,col(end || start));
    if (!end) return new Monaco.Range(1,1,1,1);
    return end < model.getLineCount() ? new Monaco.Range(1,1,end+1,1) : new Monaco.Range(1,1,end,col(end));
  }

  revert() {
    const doc = this.doc, c = this.changes?.[this.index];
    if (!c || this.restore.hidden || doc.blocked || this.editor.getModel() !== doc.model ||
        doc.model.getVersionId() !== this.version) return;
    const first = c.modifiedEndLineNumber ? c.modifiedStartLineNumber : c.modifiedStartLineNumber+1;
    const preceding = first > 1;
    const source = SftpComparison.range(this.original,c.originalStartLineNumber,c.originalEndLineNumber,preceding);
    const range = SftpComparison.range(doc.model,c.modifiedStartLineNumber,c.modifiedEndLineNumber,preceding);
    this.begin();
    try {
      this.editor.pushUndoStop();
      if (!this.editor.executeEdits('restore',[{range,text:this.original.getValueInRange(source)}]))
        this.failed(this.labels.failed);
      this.editor.pushUndoStop();
    } catch { this.failed(this.labels.failed); }
  }

  close(focus = false) {
    if (!this.doc) return;
    clearTimeout(this.deadline);
    this.observer.disconnect();
    this.subscription?.dispose();
    this.subscription = null;
    this.highlight?.clear();
    this.highlight = null;
    this.diff?.setModel(null);
    // Detaching alone defers Monaco's cancellation until a later tick.
    // Cancel in-flight comparisons before releasing either text model.
    this.viewModel?.dispose();
    this.viewModel = null;
    this.original?.dispose();
    this.diff = this.original = this.doc = this.changes = null;
    this.panel.hidden = true;
    document.querySelector('main').inert = document.querySelector('footer').inert = false;
    this.editor.layout();
    if (focus) this.editor.focus();
  }
}

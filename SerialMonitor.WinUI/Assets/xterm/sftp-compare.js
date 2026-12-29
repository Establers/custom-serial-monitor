'use strict';

// The right pane shares the live model but is read-only. Only an explicit
// restore against the saved baseline edits it, through the normal undo stack.
class SftpComparison {
  constructor(editor, labels) {
    this.editor = editor;
    this.labels = labels;
    this.panel = document.querySelector('#comparison');
    this.host = document.querySelector('#diff');
    this.observer = new ResizeObserver(() => this.diff?.layout());
    this.status = document.querySelector('#diff-count');
    this.previous = document.querySelector('#prev-change');
    this.next = document.querySelector('#next-change');
    this.restore = document.querySelector('#restore-change');
    this.layout = document.querySelector('#diff-layout');
    const close = document.querySelector('#close-diff');
    this.previous.title = labels.previous;
    this.next.title = labels.next;
    this.restore.textContent = labels.restore;
    close.title = labels.close + ' (Esc)';
    for (const button of [close,this.previous,this.next]) button.setAttribute('aria-label',button.title);
    this.previous.onclick = () => this.move(-1);
    this.next.onclick = () => this.move(1);
    this.restore.onclick = () => this.revert();
    close.onclick = () => this.close(true);
    this.layout.onclick = () => {
      this.side = !this.side;
      this.diff?.updateOptions({renderSideBySide:this.side});
      this.update();
    };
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
    this.side = this.panel.clientWidth >= 640;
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
      this.subscription = this.diff.onDidUpdateDiff(() => {
        const result = this.diff.getDiffComputationResult();
        if (!result || result.quitEarly) {
          this.changes = null;
          this.update();
          this.status.textContent = this.labels.incomplete;
          return;
        }
        this.changes = result.changes;
        this.version = doc.model.getVersionId();
        this.index = Math.min(this.index, Math.max(0,this.changes.length-1));
        this.move(0);
      });
      this.diff.setModel({original:this.original, modified:doc.model});
      this.diff.getModifiedEditor().focus();
    } catch {
      this.status.textContent = this.labels.failed;
    }
  }

  move(delta) {
    const n = this.changes?.length;
    if (n) {
      this.index = (this.index + delta + n) % n;
      const change = this.changes[this.index];
      this.diff.getModifiedEditor().revealLineInCenter(Math.max(1,change.modifiedStartLineNumber));
    }
    this.update();
  }

  update() {
    const n = this.changes?.length;
    this.status.textContent = !this.changes ? '…' : n ? (this.index + 1) + ' / ' + n : this.labels.same;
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
    if (!c || this.restore.hidden || doc.blocked || doc.model.getVersionId() !== this.version) return;
    const first = c.modifiedEndLineNumber ? c.modifiedStartLineNumber : c.modifiedStartLineNumber+1;
    const preceding = first > 1;
    const source = SftpComparison.range(this.original,c.originalStartLineNumber,c.originalEndLineNumber,preceding);
    const range = SftpComparison.range(doc.model,c.modifiedStartLineNumber,c.modifiedEndLineNumber,preceding);
    this.changes = null;
    this.update();
    this.editor.pushUndoStop();
    this.editor.executeEdits('restore',[{range,text:this.original.getValueInRange(source)}]);
    this.editor.pushUndoStop();
  }

  close(focus = false) {
    if (!this.doc) return;
    this.observer.disconnect();
    this.subscription?.dispose();
    this.subscription = null;
    this.diff?.setModel(null);
    this.original?.dispose();
    this.diff = this.original = this.doc = this.changes = null;
    this.panel.hidden = true;
    document.querySelector('main').inert = document.querySelector('footer').inert = false;
    this.editor.layout();
    if (focus) this.editor.focus();
  }
}

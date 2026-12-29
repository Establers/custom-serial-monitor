'use strict';

// A single overlay in Monaco's glyph margin also covers deleted lines, which
// occupy view zones and have no line number in the modified model.
class SftpRevertGutter {
  constructor(editor, labels, revert) {
    this.editor = editor;
    this.labels = labels;
    this.revert = revert;
    this.node = document.createElement('div');
    this.node.className = 'sftp-gutter';
    this.buttons = new Map();
    editor.addOverlayWidget(this);
    const schedule = () => {
      if (!this.frame && this.changes) this.frame = requestAnimationFrame(() => {
        this.frame = 0;
        this.render();
      });
    };
    this.listeners = [editor.onDidScrollChange(schedule), editor.onDidLayoutChange(schedule),
      editor.onDidChangeViewZones(schedule)];
  }

  getId() { return 'sftp.revertGutter'; }
  getDomNode() { return this.node; }
  getPosition() { return null; }

  set(changes, side, active) {
    if (this.changes !== changes) {
      this.node.replaceChildren();
      this.buttons.clear();
      this.changes = changes;
    }
    this.side = side;
    this.active = active;
    this.render();
  }

  create(index) {
    const change = this.changes[index], labels = this.labels;
    const deleted = !change.modifiedEndLineNumber;
    const start = deleted ? change.originalStartLineNumber : change.modifiedStartLineNumber;
    const end = deleted ? change.originalEndLineNumber : change.modifiedEndLineNumber;
    const button = document.querySelector('#revert-button').content.firstElementChild.cloneNode(true);
    button.title = deleted ? labels.restoreDeletion : !change.originalEndLineNumber ? labels.removeAddition : labels.restore;
    button.setAttribute('aria-label',labels.revertLabel(button.title,start === end ? start : start + '–' + end));
    button.onmousedown = event => { event.preventDefault(); event.stopPropagation(); };
    button.onmouseup = event => event.stopPropagation();
    button.onclick = event => {
      event.stopPropagation();
      if (event.detail > 1 || !button.isConnected || this.buttons.get(index) !== button) return;
      // Scrolling and view-zone changes can move a hunk before the next
      // animation frame has moved its button. Never apply a stale click.
      const y = this.top(change) - this.editor.getScrollTop();
      if (Math.abs(y - parseFloat(button.style.top)) >= 0.5) {
        this.render();
        return;
      }
      this.editor.focus();
      this.revert(index,change);
    };
    this.buttons.set(index,button);
    this.node.appendChild(button);
    return button;
  }

  top(change) {
    const line = change.modifiedStartLineNumber;
    if (!line) return 0;
    return change.modifiedEndLineNumber ? this.editor.getTopForLineNumber(line)
      : this.editor.getBottomForLineNumber(line);
  }

  render() {
    if (!this.changes?.length || !this.editor.getModel()) return;
    const {height,glyphMarginLeft,glyphMarginWidth,contentWidth,horizontalScrollbarHeight} = this.editor.getLayoutInfo();
    const bottom = height - (this.editor.getScrollWidth() > contentWidth ? horizontalScrollbarHeight : 0);
    const row = this.editor.getOption(Monaco.editor.EditorOption.lineHeight);
    const scroll = this.editor.getScrollTop();
    Object.assign(this.node.style,{left:glyphMarginLeft+'px',width:glyphMarginWidth+'px',height:Math.max(0,bottom)+'px'});
    const top = i => this.top(this.changes[i]) - scroll;
    // Search the ordered hunks and keep only the visible buttons in the DOM.
    let first = 0, end = this.changes.length;
    while (first < end) {
      const mid = (first + end) >>> 1;
      if (top(mid) + row <= 0) first = mid + 1;
      else end = mid;
    }
    for (; end < this.changes.length; end++) {
      const y = top(end);
      if (y >= bottom) break;
      const button = this.buttons.get(end) || this.create(end);
      button.style.top = y + 'px';
      button.style.height = row + 'px';
      button.setAttribute('aria-current',String(end === this.active));
      button.classList.toggle('is-undo', !this.side || !this.changes[end].originalEndLineNumber);
    }
    for (const [index,button] of this.buttons) {
      if (index >= first && index < end) continue;
      button.remove();
      this.buttons.delete(index);
    }
  }

  dispose() {
    cancelAnimationFrame(this.frame);
    for (const listener of this.listeners) listener.dispose();
    this.set(null,false);
    this.editor.removeOverlayWidget(this);
  }
}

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
      try {
        this.diff.layout();
        this.arrange();
      } catch { this.failed(this.labels.failed); }
    });
    this.status = document.querySelector('#diff-count');
    this.previous = document.querySelector('#prev-change');
    this.next = document.querySelector('#next-change');
    this.layout = document.querySelector('#diff-layout');
    const close = document.querySelector('#close-diff');
    this.previous.title = labels.previous;
    this.next.title = labels.next;
    close.title = labels.close + ' (Esc)';
    for (const button of [close,this.previous,this.next]) button.setAttribute('aria-label',button.title);
    this.previous.onclick = () => this.move(-1);
    this.next.onclick = () => this.move(1);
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
    this.gutter?.set(this.changes,side,this.index);
    this.layout.textContent = side ? this.labels.inline : this.labels.side;
  }

  open(doc, other) {
    if (doc.blocked || doc.composing || doc.model.isDisposed() || this.editor.getModel() !== doc.model) return;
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
        maxFileSize:16, glyphMargin:!other, renderMarginRevertIcon:false, renderGutterMenu:false, contextmenu:false,
        minimap:{enabled:false}, stickyScroll:{enabled:false}, links:false, dragAndDrop:false,
        fontFamily,fontSize,lineHeight,fontLigatures:false,lineNumbersMinChars:3,scrollBeyondLastLine:false,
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
        try {
          const result = this.diff.getDiffComputationResult();
          if (!result) return;
          clearTimeout(this.deadline);
          if (result.quitEarly) return this.failed(this.labels.incomplete);
          this.changes = result.changes;
          this.version = doc.model.getVersionId();
          this.index = Math.min(this.index, Math.max(0,this.changes.length-1));
          this.move(0);
        } catch { this.failed(this.labels.failed); }
      });
      this.begin();
      this.viewModel = this.diff.createViewModel({original,modified:doc.model});
      this.diff.setModel(this.viewModel);
      if (!other) {
        this.gutter = new SftpRevertGutter(this.diff.getModifiedEditor(),this.labels,
          (index,change) => this.revert(index,change));
        this.gutter.set(this.changes,this.side,this.index);
      }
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
    this.changes = null;
    this.previous.disabled = this.next.disabled = this.layout.hidden = true;
    this.status.textContent = message + ' · ' + this.labels.retry;
    // Monaco may be notifying its observers. Detach after the transaction,
    // and only if this is still the comparison that failed.
    const original = this.original;
    queueMicrotask(() => {
      if (this.doc && this.original === original) this.release();
    });
  }

  move(delta) {
    const n = this.changes?.length;
    if (n) {
      this.index = (this.index + delta + n) % n;
      const change = this.changes[this.index];
      const right = this.diff.getModifiedEditor();
      const line = Math.max(1,change.modifiedStartLineNumber);
      if (!change.modifiedStartLineNumber) right.setScrollTop(0);
      else right.revealLineInCenter(line);
      const end = change.modifiedEndLineNumber;
      this.highlight ??= right.createDecorationsCollection();
      // A deletion has no modified line. Never mark the preceding unchanged line.
      this.highlight.set(end ? [{range:new Monaco.Range(line,1,end,1),
        options:{isWholeLine:true,className:'sftp-selected-change'}}] : []);
    }
    this.update();
  }

  update() {
    const n = this.changes?.length;
    if (!n) this.highlight?.clear();
    this.gutter?.set(this.changes,this.side,this.index);
    this.status.textContent = !this.changes ? '…' : n ? this.labels.change + ' ' + (this.index + 1) + ' / ' + n : this.labels.same;
    this.previous.disabled = this.next.disabled = !n || n < 2;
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

  revert(index,c) {
    const doc = this.doc;
    if (!doc || !this.gutter || this.changes?.[index] !== c || doc.blocked || this.editor.getModel() !== doc.model ||
        doc.model.getVersionId() !== this.version) return;
    this.index = index;
    try {
      const first = c.modifiedEndLineNumber ? c.modifiedStartLineNumber : c.modifiedStartLineNumber+1;
      const preceding = first > 1;
      const source = SftpComparison.range(this.original,c.originalStartLineNumber,c.originalEndLineNumber,preceding);
      const range = SftpComparison.range(doc.model,c.modifiedStartLineNumber,c.modifiedEndLineNumber,preceding);
      this.begin();
      const text = this.original.getValueInRange(source);
      this.editor.pushUndoStop();
      if (!this.editor.executeEdits('restore',[{range,text}]))
        this.failed(this.labels.failed);
      this.editor.pushUndoStop();
    } catch { this.failed(this.labels.failed); }
  }

  release() {
    clearTimeout(this.deadline);
    this.observer.disconnect();
    // Invalidate pending callbacks first. A failure in one Monaco cleanup
    // must not strand the draft behind an inert editor or skip cancellation.
    const {subscription,gutter,highlight,diff,viewModel,original} = this;
    this.subscription = this.gutter = this.highlight = this.changes = null;
    this.diff = this.viewModel = this.original = null;
    for (const cleanup of [
      () => subscription?.dispose(),
      () => gutter?.dispose(),
      () => highlight?.clear(),
      () => diff?.setModel(null),
      // setModel(null) alone defers cancellation until a later tick.
      () => viewModel?.dispose(),
      () => original?.dispose()
    ]) {
      try { cleanup(); }
      catch (error) { console.warn('SFTP comparison cleanup',error); }
    }
  }

  close(focus = false) {
    if (!this.doc) return;
    this.doc = null;
    this.release();
    this.panel.hidden = true;
    document.querySelector('main').inert = document.querySelector('footer').inert = false;
    this.editor.layout();
    if (focus) this.editor.focus();
  }
}

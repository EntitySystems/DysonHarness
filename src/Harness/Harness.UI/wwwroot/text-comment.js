/**
 * Stateless selection reader shared by the file viewer and the Meta chat ("select + comment").
 * Blazor drives it: mouseup / shift+key handlers call read(root) through DysonCircuitJs.
 *
 * read(root) returns {text, key, startLine, endLine, top, left} when the selection is non-blank and
 * lies inside ONE [data-comment-key] element under root; otherwise null. Leading/trailing parts of the
 * selection that are only chrome (whitespace, or user-select:none such as the bubble header and the
 * per-bubble Comment pill, which Selection.toString() leaves out too) are tolerated and clamped away.
 * Lines come from [data-line] (code) or [data-start-line]/[data-end-line] (markdown block);
 * null when absent. top/left are px relative to root (the floating button anchor, at the selection end;
 * flipped above the selection when it would fall below the nearest scroller's visible bottom, and kept
 * inside the visible area).
 *
 * watch(root, dotnetRef) is called after a non-null read: when the selection stops being readable or
 * changes to other text (collapsed, moved outside root, re-selected without a mouseup, or Esc, which also
 * clears it) it calls dotnetRef.SelectionGone(text) once with the text it was watching, and disarms.
 * unwatch(root) disarms without calling back.
 */
window.dysonTextComment = {
  read: function (root) {
    if (!root || !window.getSelection) return null;
    var active = document.activeElement;
    if (active && (active.tagName === "TEXTAREA" || active.tagName === "INPUT")) return null;
    var sel = window.getSelection();
    if (!sel || sel.rangeCount === 0 || sel.isCollapsed) return null;
    var range = sel.getRangeAt(0);

    // Start in a body, or (selection began in chrome such as the role label) the body the selection ends in.
    var keyEl = this._keyEl(range.startContainer, root) || this._keyEl(range.endContainer, root);
    if (!keyEl) return null;

    var kr = document.createRange();
    kr.selectNodeContents(keyEl);
    var clamped = range.cloneRange();
    if (range.compareBoundaryPoints(Range.END_TO_END, kr) > 0) {
      var tail = document.createRange();
      tail.setStart(kr.endContainer, kr.endOffset);
      tail.setEnd(range.endContainer, range.endOffset);
      if (!this._chromeOnly(tail, root)) return null; // spans into another block
      clamped.setEnd(kr.endContainer, kr.endOffset);
    }
    if (range.compareBoundaryPoints(Range.START_TO_START, kr) < 0) {
      var head = document.createRange();
      head.setStart(range.startContainer, range.startOffset);
      head.setEnd(kr.startContainer, kr.startOffset);
      if (!this._chromeOnly(head, root)) return null; // starts in another block
      clamped.setStart(kr.startContainer, kr.startOffset);
    }

    // Rendered text (skips user-select:none controls such as the hover Comment buttons). Clamped parts are chrome only.
    var text = (sel.toString() || "").trim();
    if (!text) return null;

    var startLine = null;
    var endLine = null;
    var s = this._lineEl(clamped.startContainer, keyEl);
    if (s) {
      startLine = this._int(s.getAttribute("data-line") || s.getAttribute("data-start-line"));
      endLine = startLine;
    }
    var e = this._lineEl(clamped.endContainer, keyEl);
    if (e) {
      var last = this._int(e.getAttribute("data-line") || e.getAttribute("data-end-line"));
      // Ends exactly at the start of a code line (triple-click): that line is not selected.
      if (last !== null && e.hasAttribute("data-line") && startLine !== null && last > startLine
          && this._atStart(e, clamped.endContainer, clamped.endOffset)) {
        last -= 1;
      }
      if (last !== null) endLine = last;
    }
    if (startLine !== null && endLine !== null && endLine < startLine) endLine = startLine;

    var rect = clamped.getBoundingClientRect();
    var rects = Array.prototype.filter.call(clamped.getClientRects(), function (r) { return r.width > 0 && r.height > 0; });
    var first = rects.length ? rects[0] : rect;
    var last = rects.length ? rects[rects.length - 1] : rect;
    var rr = root.getBoundingClientRect();
    // Offsets are in root's scrollable content space, so an absolute child of root scrolls with the text.
    // Anchored under the selection end; above its first line when that would leave the visible area.
    var gap = 6;
    var btnH = 28;
    var btnW = 90;
    var vis = this._visible(root);
    var y = last.bottom + gap; // viewport px
    if (y + btnH > vis.bottom) y = first.top - gap - btnH;
    // A selection taller than the view: keep the button reachable.
    y = Math.max(vis.top + gap, Math.min(y, vis.bottom - btnH - gap));
    var top = Math.round(y - rr.top + root.scrollTop);
    var left = Math.round(Math.max(0, Math.min(last.right - rr.left + root.scrollLeft - btnW, root.clientWidth - 110)));
    return {
      text: text,
      key: keyEl.getAttribute("data-comment-key"),
      startLine: startLine,
      endLine: endLine,
      top: top,
      left: left
    };
  },

  clear: function () {
    var sel = window.getSelection && window.getSelection();
    if (sel) sel.removeAllRanges();
  },

  _watchers: [],

  watch: function (root, ref) {
    if (!root || !ref) return;
    this.unwatch(root);
    var self = this;
    // Baseline taken now: the selection may already have changed since Blazor's read (two round trips).
    var base = this.read(root);
    var sig = base ? base.key + "\n" + base.text : null;
    var w = { root: root, raf: 0 };
    var gone = function () {
      if (self._watchers.indexOf(w) < 0) return;
      self.unwatch(root);
      ref.invokeMethodAsync("SelectionGone", base ? base.text : null).catch(function () { /* disposed component / lost circuit */ });
    };
    w.onSel = function () {
      if (w.raf) return;
      w.raf = requestAnimationFrame(function () {
        w.raf = 0;
        if (self._watchers.indexOf(w) < 0) return;
        var now = self.read(root);
        if (!now || now.key + "\n" + now.text !== sig) gone(); // lost, or changed without a mouseup
      });
    };
    w.onKey = function (e) {
      if (e.key !== "Escape") return;
      self.clear();
      gone();
    };
    document.addEventListener("selectionchange", w.onSel);
    document.addEventListener("keydown", w.onKey);
    this._watchers.push(w);
    if (!base) gone();
  },

  /** Disarms the watcher on root without calling back. A null root (detached element) is a no-op. */
  unwatch: function (root) {
    if (!root) return;
    var keep = [];
    for (var i = 0; i < this._watchers.length; i++) {
      var w = this._watchers[i];
      if (w.root !== root) { keep.push(w); continue; }
      if (w.raf) cancelAnimationFrame(w.raf);
      document.removeEventListener("selectionchange", w.onSel);
      document.removeEventListener("keydown", w.onKey);
    }
    this._watchers = keep;
  },

  /**
   * True when every text run the range covers is blank or user-select:none (role label, Comment pill).
   * Only what Selection.toString() also omits counts as chrome, so the returned text never carries it.
   */
  _chromeOnly: function (range, root) {
    var scope = range.commonAncestorContainer;
    if (scope.nodeType !== 1) scope = scope.parentNode;
    var walker = document.createTreeWalker(scope, NodeFilter.SHOW_TEXT);
    for (var n = walker.nextNode(); n; n = walker.nextNode()) {
      if (!range.intersectsNode(n)) continue;
      var from = n === range.startContainer ? range.startOffset : 0;
      var to = n === range.endContainer ? range.endOffset : n.data.length;
      if (!n.data.slice(from, to).trim()) continue;
      var el = n.parentElement;
      var none = false;
      for (var p = el; p && p !== root && !none; p = p.parentElement) {
        none = getComputedStyle(p).userSelect === "none";
      }
      if (!none) return false;
    }
    return true;
  },

  /** Top/bottom (viewport px) of what the user can see of root: nearest scrolling ancestor, within the window. */
  _visible: function (root) {
    for (var el = root; el && el !== document.body; el = el.parentElement) {
      var oy = getComputedStyle(el).overflowY;
      if ((oy === "auto" || oy === "scroll") && el.scrollHeight > el.clientHeight) {
        var r = el.getBoundingClientRect();
        return { top: Math.max(0, r.top), bottom: Math.min(window.innerHeight, r.bottom) };
      }
    }
    return { top: 0, bottom: window.innerHeight };
  },

  _el: function (node) {
    return node && node.nodeType === 1 ? node : node && node.parentElement;
  },

  _keyEl: function (node, root) {
    var el = this._el(node);
    var key = el && el.closest ? el.closest("[data-comment-key]") : null;
    return key && root.contains(key) ? key : null;
  },

  _lineEl: function (node, keyEl) {
    var el = this._el(node);
    var line = el && el.closest ? el.closest("[data-line],[data-start-line]") : null;
    if (line && keyEl.contains(line)) return line;
    return keyEl.hasAttribute("data-start-line") ? keyEl : null;
  },

  _atStart: function (el, node, offset) {
    var r = document.createRange();
    r.setStart(el, 0);
    r.setEnd(node, offset);
    return r.toString() === "";
  },

  _int: function (v) {
    var n = parseInt(v, 10);
    return isNaN(n) ? null : n;
  }
};

/**
 * Stateless selection reader shared by the file viewer and the Meta chat ("select + comment").
 * Blazor drives it: mouseup / shift+key handlers call read(root) through DysonCircuitJs.
 *
 * read(root) returns {text, key, startLine, endLine, top, left} when the selection is non-blank and
 * lies inside ONE [data-comment-key] element under root; otherwise null. A trailing run of
 * whitespace past that element (what a triple-click selects) is tolerated and clamped away.
 * Lines come from [data-line] (code) or [data-start-line]/[data-end-line] (markdown block);
 * null when absent. top/left are px relative to root (the floating button anchor).
 */
window.dysonTextComment = {
  read: function (root) {
    if (!root || !window.getSelection) return null;
    var active = document.activeElement;
    if (active && (active.tagName === "TEXTAREA" || active.tagName === "INPUT")) return null;
    var sel = window.getSelection();
    if (!sel || sel.rangeCount === 0 || sel.isCollapsed) return null;
    var range = sel.getRangeAt(0);

    var keyEl = this._keyEl(range.startContainer, root);
    if (!keyEl) return null;

    var kr = document.createRange();
    kr.selectNodeContents(keyEl);
    var clamped = range.cloneRange();
    if (range.compareBoundaryPoints(Range.END_TO_END, kr) > 0) {
      var tail = document.createRange();
      tail.setStart(kr.endContainer, kr.endOffset);
      tail.setEnd(range.endContainer, range.endOffset);
      if (tail.toString().trim() !== "") return null; // spans into another block
      clamped.setEnd(kr.endContainer, kr.endOffset);
    }
    if (range.compareBoundaryPoints(Range.START_TO_START, kr) < 0) return null;

    // Rendered text (skips user-select:none controls such as the hover Comment buttons). The clamped tail is whitespace only.
    var text = sel.toString();
    if (!text || !text.trim()) return null;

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
    var rr = root.getBoundingClientRect();
    // Offsets are in root's scrollable content space, so an absolute child of root scrolls with the text.
    var top = Math.round(rect.bottom - rr.top + root.scrollTop + 6);
    var left = Math.round(Math.max(0, Math.min(rect.left - rr.left + root.scrollLeft, root.clientWidth - 110)));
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

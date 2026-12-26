window.dysonUi = {
  /**
   * The blanket `prefers-reduced-motion` rule in app.css only covers declarative CSS, and
   * the preference also suppresses `transitionend` / `animationend`. Anything orchestrated
   * in JS or C# (DysonTransition's exit window, stream-text chunk fades) must ask here and
   * collapse its own duration to zero.
   */
  prefersReducedMotion: function () {
    return window.matchMedia("(prefers-reduced-motion: reduce)").matches;
  },

  /**
   * Focus restore for overlays: capture before the overlay takes focus, restore after its
   * node is gone. Restore is skipped unless focus was actually lost with the removed node
   * (activeElement is body/null), so clicking elsewhere while open is not overridden.
   * ponytail: ceiling = one global stack; fine for nested overlays, not for concurrent roots.
   */
  _focusStack: [],
  captureFocus: function () {
    var el = document.activeElement;
    this._focusStack.push(el && el !== document.body ? el : null);
  },
  restoreFocus: function () {
    var el = this._focusStack.pop();
    if (!el || !el.isConnected || typeof el.focus !== "function") return;
    var active = document.activeElement;
    if (active && active !== document.body) return;
    el.focus();
  },

  isNarrow: function (maxWidthPx) {
    return window.matchMedia("(max-width: " + maxWidthPx + "px)").matches;
  },
  watchNarrow: function (maxWidthPx, dotNetRef) {
    var mql = window.matchMedia("(max-width: " + maxWidthPx + "px)");
    var handler = function (e) {
      dotNetRef.invokeMethodAsync("OnNarrowChanged", e.matches);
    };
    if (mql.addEventListener)
      mql.addEventListener("change", handler);
    else
      mql.addListener(handler);
    return {
      dispose: function () {
        if (mql.removeEventListener)
          mql.removeEventListener("change", handler);
        else
          mql.removeListener(handler);
      }
    };
  }
};

window.dysonTheme = {
  get: function () {
    try {
      var raw = localStorage.getItem("dyson-theme");
      return raw ? JSON.parse(raw) : null;
    } catch {
      return null;
    }
  },
  set: function (theme, accent) {
    localStorage.setItem("dyson-theme", JSON.stringify({ theme: theme, accent: accent }));
    document.documentElement.setAttribute("data-theme", theme);
    document.documentElement.setAttribute("data-accent", accent);
    if (window.dysonShell && window.dysonShell.notifyTheme)
      window.dysonShell.notifyTheme(theme);
  },
  apply: function (theme, accent) {
    document.documentElement.setAttribute("data-theme", theme);
    document.documentElement.setAttribute("data-accent", accent);
    if (window.dysonShell && window.dysonShell.notifyTheme)
      window.dysonShell.notifyTheme(theme);
  },
  getResolved: function () {
    var root = document.documentElement;
    return {
      theme: root.getAttribute("data-theme"),
      accentHex: window.getComputedStyle(root).getPropertyValue("--accent").trim()
    };
  }
};

window.dysonWorkdir = {
  get: function () {
    try {
      return localStorage.getItem("dyson-workdir");
    } catch {
      return null;
    }
  },
  set: function (id) {
    try {
      if (id)
        localStorage.setItem("dyson-workdir", id);
      else
        localStorage.removeItem("dyson-workdir");
      // Picking a local work directory ends the remote restore (plan 468 Q10).
      localStorage.removeItem("dyson-workdir-remote");
    } catch {
      // Ignore quota / private mode failures.
    }
  },
  /** "{peerId}:{workDirectoryId}" of the last open remote Meta page; startup tries it for 5 s. */
  getRemote: function () {
    try {
      return localStorage.getItem("dyson-workdir-remote");
    } catch {
      return null;
    }
  },
  setRemote: function (value) {
    try {
      if (value)
        localStorage.setItem("dyson-workdir-remote", value);
      else
        localStorage.removeItem("dyson-workdir-remote");
    } catch {
      // Ignore quota / private mode failures.
    }
  }
};

/**
 * Boot readiness. Server-side hydrate finishing does not mean the page can service
 * clicks: on a cold client the main thread is still busy loading and running scripts,
 * so events queue behind that work and the shell feels dead. Resolves once the main
 * thread goes idle (or after maxWaitMs) so the splash can cover the whole dead window.
 */
window.dysonBoot = {
  waitUntilResponsive: function (maxWaitMs) {
    var cap = typeof maxWaitMs === "number" && maxWaitMs > 0 ? maxWaitMs : 10000;
    return new Promise(function (resolve) {
      var done = false;
      var finish = function () {
        if (done)
          return;
        done = true;
        resolve(true);
      };

      var timer = setTimeout(finish, cap);
      var settle = function () {
        clearTimeout(timer);
        finish();
      };

      if (typeof window.requestIdleCallback === "function") {
        // timeout keeps this honest if the thread never reports a real idle period.
        window.requestIdleCallback(settle, { timeout: cap });
        return;
      }

      // Two rAFs: the first lands in the current frame, the second after it is painted.
      requestAnimationFrame(function () {
        requestAnimationFrame(function () {
          setTimeout(settle, 0);
        });
      });
    });
  }
};

// Called after blazor.web.js. Client navigateTo never enters server NavigateToCore,
// so a canceled interop cannot tear the circuit down.
window.dysonNav = {
  go: function (uri, replace) {
    if (!window.Blazor || typeof Blazor.navigateTo !== "function")
      return;
    Blazor.navigateTo(uri, { forceLoad: false, replaceHistoryEntry: !!replace });
  }
};

/** Prevent textarea default for overlay nav keys while data-slash-open is set. */
window.dysonComposer = {
  attachSlashGuard: function (el) {
    if (!el || el._dysonSlashGuard) return;
    el._dysonSlashGuard = true;
    el.addEventListener("keydown", function (e) {
      if (el.getAttribute("data-slash-open") !== "1") return;
      if (e.key === "ArrowUp" || e.key === "ArrowDown" || e.key === "Escape") {
        e.preventDefault();
        return;
      }
      if (e.key === "Enter" && !e.ctrlKey && !e.shiftKey && !e.altKey && !e.metaKey)
        e.preventDefault();
    });
  },

  /** True when pasting pasteLength chars over a selection would leave the box longer than max (UTF-16 units). */
  pasteOverflows: function (boxLength, selectedLength, pasteLength, max) {
    return max > 0 && boxLength - selectedLength + pasteLength > max;
  },

  /**
   * True when the box value would exceed maxBytes as the UTF-8 JSON string oninput sends to the
   * circuit (the Blazor hub drops messages over 32 KB). CJK is 3 bytes per char, so 20,000 chars is not enough.
   */
  pasteOverflowsBytes: function (value, maxBytes) {
    return maxBytes > 0 && new TextEncoder().encode(JSON.stringify(value)).length > maxBytes;
  },

  openFileInput: function (shell) {
    if (!shell) return;
    var input = shell.querySelector(".composer-attach__input");
    if (input) input.click();
  },

  /**
   * Paste/drop → hidden InputFile (Blazor OpenReadStream), not base64 hub interop.
   * Capture-phase dragover/drop so textarea never triggers browser navigation.
   * options.maxPasteChars: a text paste that would leave the textarea longer than this is not
   * inserted; it goes through the same InputFile as a text/plain File named options.pasteFileName.
   */
  attachFileCapture: function (el, dotNetRef, options) {
    if (!el || el._dysonImageCapture || !dotNetRef) return;
    el._dysonImageCapture = true;
    el._dysonImageDotNet = dotNetRef;
    var pasteMax = options && options.maxPasteChars > 0 ? options.maxPasteChars : 0;
    var pasteMaxBytes = options && options.maxPasteBytes > 0 ? options.maxPasteBytes : 0;
    var pasteName = (options && options.pasteFileName) || "__dyson-long-paste__.txt";

    function hasFilePayload(dt) {
      if (!dt || !dt.types) return false;
      for (var i = 0; i < dt.types.length; i++) {
        if (dt.types[i] === "Files") return true;
      }
      return false;
    }

    function forwardFilesToInput(fileList) {
      var input = el.querySelector(".composer-attach__input");
      if (!input || input.disabled || !fileList || !fileList.length) return;
      var dt = new DataTransfer();
      for (var i = 0; i < fileList.length; i++)
        dt.items.add(fileList[i]);
      input.files = dt.files;
      input.dispatchEvent(new Event("change", { bubbles: true }));
    }

    el._dysonPaste = function (e) {
      var cd = e.clipboardData;
      var items = cd && cd.items;
      if (!items) return;
      var dt = new DataTransfer();
      for (var i = 0; i < items.length; i++) {
        var item = items[i];
        if (item.kind !== "file") continue;
        var file = item.getAsFile();
        if (!file) continue;
        dt.items.add(file);
      }
      if (dt.files.length) {
        e.preventDefault();
        e.stopPropagation();
        forwardFilesToInput(dt.files);
        return;
      }

      // Long text paste: leave the box as it is and upload the text instead. Blob encodes UTF-8
      // and keeps line endings; the clipboard is untouched, so a failed save loses nothing.
      var ta = e.target;
      if (!pasteMax || !ta || ta.tagName !== "TEXTAREA") return;
      var input = el.querySelector(".composer-attach__input");
      if (!input || input.disabled) return; // nowhere to upload: paste as before
      var text = cd.getData("text/plain");
      if (!text) return;
      // The textarea stores CRLF as LF, so count what it would hold; the file keeps the original text.
      var inserted = text.replace(/\r\n?/g, "\n");
      var start = ta.selectionStart || 0, end = ta.selectionEnd || 0;
      var overflow = window.dysonComposer.pasteOverflows(ta.value.length, Math.max(0, end - start), inserted.length, pasteMax)
        || window.dysonComposer.pasteOverflowsBytes(ta.value.slice(0, start) + inserted + ta.value.slice(end), pasteMaxBytes);
      if (!overflow) return;
      e.preventDefault();
      e.stopPropagation();
      forwardFilesToInput([new File([text], pasteName, { type: "text/plain" })]);
    };

    el._dysonDragOver = function (e) {
      if (!hasFilePayload(e.dataTransfer)) return;
      e.preventDefault();
      e.stopPropagation();
      if (e.dataTransfer) e.dataTransfer.dropEffect = "copy";
      el._dysonImageDotNet.invokeMethodAsync("SetDragOver", true);
    };

    el._dysonDragLeave = function (e) {
      if (e.relatedTarget && el.contains(e.relatedTarget)) return;
      el._dysonImageDotNet.invokeMethodAsync("SetDragOver", false);
    };

    el._dysonDrop = function (e) {
      if (!hasFilePayload(e.dataTransfer)) return;
      // Always cancel default when Files are advertised (even if files.length is briefly 0).
      e.preventDefault();
      e.stopPropagation();
      el._dysonImageDotNet.invokeMethodAsync("SetDragOver", false);
      var files = e.dataTransfer && e.dataTransfer.files;
      if (!files || !files.length) return;
      forwardFilesToInput(files);
    };

    el.addEventListener("paste", el._dysonPaste, true);
    el.addEventListener("dragover", el._dysonDragOver, true);
    el.addEventListener("dragleave", el._dysonDragLeave, true);
    el.addEventListener("drop", el._dysonDrop, true);
  },

  /** Alias for existing Blazor call sites. */
  attachImageCapture: function (el, dotNetRef, options) {
    return this.attachFileCapture(el, dotNetRef, options);
  },

  detachFileCapture: function (el) {
    if (!el || !el._dysonImageCapture) return;
    el.removeEventListener("paste", el._dysonPaste, true);
    el.removeEventListener("dragover", el._dysonDragOver, true);
    el.removeEventListener("dragleave", el._dysonDragLeave, true);
    el.removeEventListener("drop", el._dysonDrop, true);
    el._dysonImageCapture = false;
    el._dysonImageDotNet = null;
  },

  detachImageCapture: function (el) {
    return this.detachFileCapture(el);
  }
};

/**
 * Sticky turn headers: IntersectionObserver on a sentinel above `.turn-block__header`
 * toggles `.turn-block__header--stuck` when the header is pinned inside `.chat-panel__turns`.
 * Class toggle only — no Blazor round-trip (keeps expand/collapse + context menu intact).
 */
window.dysonStickyHeader = {
  attach: function (sentinel, header) {
    if (!sentinel || !header || header._dysonStickyBound) return;
    var root = header.closest(".chat-panel__turns");
    if (!root) return;

    var observer = new IntersectionObserver(
      function (entries) {
        var entry = entries[0];
        if (!entry) return;
        header.classList.toggle("turn-block__header--stuck", !entry.isIntersecting);
      },
      { root: root, threshold: 0 }
    );
    observer.observe(sentinel);
    header._dysonStickyBound = true;
    header._dysonStickyObserver = observer;
  },
  detach: function (header) {
    if (!header || !header._dysonStickyBound) return;
    if (header._dysonStickyObserver) {
      header._dysonStickyObserver.disconnect();
      header._dysonStickyObserver = null;
    }
    header.classList.remove("turn-block__header--stuck");
    header._dysonStickyBound = false;
  }
};

/** Stick-to-bottom helpers for `.chat-panel__turns`. Stick flag lives on the element so scroll can clear it synchronously (Blazor @onscroll is too late vs streaming AfterRender). */
/** Roster context menu: measure for viewport clamp, move focus between items. */
window.dysonRosterMenu = {
  measure: function (el) {
    if (!el) return null;
    var rect = el.getBoundingClientRect();
    return {
      width: rect.width,
      height: rect.height,
      viewWidth: window.innerWidth,
      viewHeight: window.innerHeight
    };
  },
  focusItem: function (menu, delta) {
    if (!menu) return;
    var items = menu.querySelectorAll('[role="menuitem"]:not(:disabled)');
    if (!items.length) return;
    var current = document.activeElement;
    var index = -1;
    for (var i = 0; i < items.length; i++) {
      if (items[i] === current) { index = i; break; }
    }
    var next = index < 0
      ? (delta < 0 ? items.length - 1 : 0)
      : (index + delta + items.length) % items.length;
    items[next].focus();
  }
};

window.dysonChat = {
  /** Default near-bottom threshold (px). Keep tight so a small upward scroll unsticks. */
  thresholdPx: 32,
  isNearBottom: function (el, thresholdPx) {
    if (!el) return true;
    var threshold = typeof thresholdPx === "number" ? thresholdPx : this.thresholdPx;
    return el.scrollHeight - el.scrollTop - el.clientHeight <= threshold;
  },
  /**
   * Bind the pin listeners once; el._dysonStick is the "pinned to bottom" flag.
   * Any user scroll up unpins at once, however small: wheel up, touch drag down, PageUp/Home/ArrowUp
   * in the feed, or a scrollTop drop we did not cause (scrollbar drag, keys elsewhere). Only a scroll
   * that ends within thresholdPx of the bottom re-pins. Our own scrolls only ever go down.
   * follow true: a ResizeObserver on el and its children keeps a pinned feed at the bottom
   * whenever content or the viewport resizes, including growth with no Blazor render.
   * Unpinned, nothing moves the view; native scroll anchoring holds it when content above changes.
   */
  attach: function (el, thresholdPx, follow) {
    if (!el || el._dysonChatBound) return;
    el._dysonChatBound = true;
    el._dysonStick = true;
    el._dysonTop = el.scrollTop;
    el._dysonH = el.scrollHeight;
    el._dysonCH = el.clientHeight;
    var threshold = typeof thresholdPx === "number" ? thresholdPx : this.thresholdPx;
    var self = this;
    // Not when the feed cannot move up, or an inner scroller (code block, surface) takes the gesture.
    var unpin = function (target) {
      if (el.scrollTop <= 0) return;
      for (var t = target; t && t !== el; t = t.parentElement) {
        if (t.scrollTop > 0 && t.scrollHeight > t.clientHeight) return;
      }
      el._dysonStick = false;
      self.syncJump(el);
    };
    el.addEventListener(
      "scroll",
      function () {
        // A drop of 1px+ with no layout change is the user. A drop alongside a height change can be a
        // clamp or scroll anchoring; wheel/touch/key intent above covers user scrolls during growth.
        var prev = el._dysonTop;
        var prevH = el._dysonH;
        var up = el.scrollTop <= prev - 1 && (el._dysonDrag || (el.scrollHeight === prevH && el.clientHeight === el._dysonCH));
        el._dysonTop = el.scrollTop;
        el._dysonH = el.scrollHeight;
        el._dysonCH = el.clientHeight;
        if (up) el._dysonStick = false;
        // Re-pin on a user scroll down into the threshold, or when a clamp left the view at the very
        // bottom. Scroll anchoring moves scrollTop by exactly the growth above the view, so a move
        // no larger than the height change is not the user.
        else if ((el.scrollTop - prev > el.scrollHeight - prevH && el.scrollTop > prev && self.isNearBottom(el, threshold)) || self.isNearBottom(el, 1))
          el._dysonStick = true;
      },
      { passive: true }
    );
    // Intent, before the scroll event lands: a resize in between must not snap the view back.
    // A wheel down near the bottom re-pins even when the feed is already at max (no scroll event).
    el.addEventListener(
      "wheel",
      function (e) {
        if (e.ctrlKey || Math.abs(e.deltaX) > Math.abs(e.deltaY)) return; // pinch-zoom, sideways swipe
        if (e.deltaY < 0) unpin(e.target);
        else if (e.deltaY > 0 && self.isNearBottom(el, threshold)) el._dysonStick = true;
      },
      { passive: true }
    );
    // Scrollbar drag (pointerdown on the scroller itself): its drops count even while content grows.
    el.addEventListener(
      "pointerdown",
      function (e) {
        if (e.target !== el) return;
        el._dysonDrag = true;
        window.addEventListener("pointerup", function () { el._dysonDrag = false; }, { once: true });
      },
      { passive: true }
    );
    el.addEventListener("touchstart", function (e) { el._dysonTouchY = e.touches[0].clientY; }, { passive: true });
    el.addEventListener(
      "touchmove",
      function (e) {
        var y = e.touches[0].clientY;
        if (y > el._dysonTouchY) unpin(e.target); // finger down = content up
        el._dysonTouchY = y;
      },
      { passive: true }
    );
    el.addEventListener(
      "keydown",
      function (e) {
        var t = e.target;
        if (e.defaultPrevented || (t && (t.isContentEditable || /^(INPUT|TEXTAREA|SELECT)$/.test(t.tagName)))) return;
        if (e.key === "PageUp" || e.key === "Home" || e.key === "ArrowUp" || e.key === "Up") unpin(t);
      },
      { passive: true }
    );
    if (follow === true && typeof ResizeObserver === "function") {
      var ro = new ResizeObserver(function () {
        if (el._dysonStick) el.scrollTop = el.scrollHeight;
        else if (self.isNearBottom(el, 1)) el._dysonStick = true; // a shrink/clamp left it at the bottom
        // Fresh baselines: an unpinned feed gets no scroll events while it grows.
        el._dysonTop = el.scrollTop;
        el._dysonH = el.scrollHeight;
        el._dysonCH = el.clientHeight;
        self.syncJump(el);
      });
      ro.observe(el);
      for (var i = 0; i < el.children.length; i++) ro.observe(el.children[i]);
      // Blazor swaps the empty state for the list (and back): observe new children too.
      new MutationObserver(function (records) {
        records.forEach(function (r) {
          r.addedNodes.forEach(function (n) { if (n.nodeType === 1) ro.observe(n); });
          r.removedNodes.forEach(function (n) { if (n.nodeType === 1) ro.unobserve(n); });
        });
      }).observe(el, { childList: true });
    }
  },
  /**
   * Floating "scroll to latest" button for a feed: toggles .is-visible straight from the scroll
   * listener (no Blazor round trip) and smooth-scrolls to the bottom on click.
   */
  bindJump: function (el, btn, thresholdPx) {
    if (!el || !btn || el._dysonJump) return;
    el._dysonJump = btn;
    el._dysonJumpPx = typeof thresholdPx === "number" ? thresholdPx : this.thresholdPx;
    var self = this;
    el.addEventListener("scroll", function () { self.syncJump(el); }, { passive: true });
    btn.addEventListener("click", function () { self.jumpToBottom(el); });
    this.syncJump(el);
  },
  /** Visible only while unpinned and away from the bottom (a pinned feed is about to follow). */
  syncJump: function (el) {
    var btn = el && el._dysonJump;
    if (!btn) return;
    btn.classList.toggle(
      "is-visible",
      el._dysonStick === false && el.scrollHeight > el.clientHeight && !this.isNearBottom(el, el._dysonJumpPx)
    );
  },
  /**
   * Smooth (instant under prefers-reduced-motion) scroll to the bottom; re-pins so new content is
   * followed. The smooth scroll only moves down, so it never reads as a user scroll up.
   */
  jumpToBottom: function (el) {
    if (!el) return;
    el._dysonStick = true;
    this.syncJump(el);
    var reduce = window.matchMedia && window.matchMedia("(prefers-reduced-motion: reduce)").matches;
    el.scrollTo({ top: el.scrollHeight, behavior: reduce ? "auto" : "smooth" });
  },
  setStick: function (el, value) {
    if (el) el._dysonStick = !!value;
  },
  /**
   * Only scrolls when pinned. Programmatic scroll goes down, so the listener keeps it pinned.
   * instant true (entry, session switch, the user sent a message): re-pin, jump now, then once more
   * on the next frame so images, code blocks, and fonts that grow scrollHeight after the first paint
   * do not leave the log short.
   */
  scrollToBottom: function (el, instant) {
    if (!el) return;
    if (el._dysonStick === false && instant !== true) { this.syncJump(el); return; }
    if (instant === true) el._dysonStick = true;
    el.scrollTop = el.scrollHeight;
    this.syncJump(el); // after the jump, so a followed append never flashes the button
    if (instant !== true) return;
    var self = this;
    requestAnimationFrame(function () {
      self.scrollToBottom(el);
    });
  }
};

// Long-paste threshold (DysonComposerUploads.MaxInlinePasteChars): at the cap stays inline, one over uploads.
console.assert(!window.dysonComposer.pasteOverflows(0, 0, 20000, 20000), "dysonComposer: paste at the cap stays inline");
console.assert(window.dysonComposer.pasteOverflows(0, 0, 20001, 20000), "dysonComposer: one over the cap uploads");
console.assert(window.dysonComposer.pasteOverflows(15000, 0, 6000, 20000), "dysonComposer: existing text counts");
console.assert(!window.dysonComposer.pasteOverflows(15000, 5000, 9000, 20000), "dysonComposer: replaced selection does not count");
console.assert(!window.dysonComposer.pasteOverflows(0, 0, 999999, 0), "dysonComposer: no cap = never uploads");
console.assert(window.dysonComposer.pasteOverflowsBytes("\u65e5".repeat(11000), 28672), "dysonComposer: 11,000 CJK chars exceed the byte cap");
console.assert(!window.dysonComposer.pasteOverflowsBytes("a".repeat(20000), 28672), "dysonComposer: 20,000 ASCII chars fit the byte cap");

// ponytail: ceiling = off-DOM synthetic el; upgrade if stick logic grows branches.
(function () {
  var el = document.createElement("div");
  el.style.cssText = "position:absolute;left:-9999px;width:40px;height:40px;overflow:auto";
  el.innerHTML = "<div style='height:400px'></div>";
  document.documentElement.appendChild(el);
  window.dysonChat.attach(el, 32);
  window.dysonChat.scrollToBottom(el);
  console.assert(el._dysonStick === true, "dysonChat: stick after scrollToBottom");
  el.dispatchEvent(new Event("scroll")); // real scroll events are async; record the position now
  var max = el.scrollTop;
  el.scrollTop = max - 10; // a tiny scroll up, still inside the 32px re-pin threshold
  el.dispatchEvent(new Event("scroll"));
  console.assert(el._dysonStick === false, "dysonChat: any scroll up unpins");
  var top = el.scrollTop;
  window.dysonChat.scrollToBottom(el);
  console.assert(el.scrollTop === top, "dysonChat: no auto-scroll while unpinned");
  el.dispatchEvent(new Event("scroll"));
  console.assert(el._dysonStick === false, "dysonChat: still unpinned without a scroll down");
  el.scrollTop = max;
  el.dispatchEvent(new Event("scroll"));
  console.assert(el._dysonStick === true, "dysonChat: scrolling back to the bottom re-pins");
  // Growth below a pinned feed (no scroll up) keeps following.
  el.firstChild.style.height = "800px";
  el.dispatchEvent(new Event("scroll"));
  console.assert(el._dysonStick === true, "dysonChat: growth is not a scroll-away");
  window.dysonChat.scrollToBottom(el);
  var maxTop = el.scrollHeight - el.clientHeight;
  console.assert(el.scrollTop === maxTop, "dysonChat: follow growth while pinned");
  el.dispatchEvent(new Event("scroll"));
  el.dispatchEvent(new WheelEvent("wheel", { deltaY: -1 }));
  console.assert(el._dysonStick === false, "dysonChat: wheel up unpins before the scroll lands");
  window.dysonChat.scrollToBottom(el, true);
  console.assert(el._dysonStick === true, "dysonChat: instant re-pins");
  el.dispatchEvent(new Event("scroll"));
  el.scrollTop = 0;
  el.dispatchEvent(new Event("scroll"));
  var jump = document.createElement("button");
  window.dysonChat.bindJump(el, jump, 80);
  console.assert(jump.classList.contains("is-visible"), "dysonChat: jump shown when scrolled up");
  el.scrollTop = el.scrollHeight - el.clientHeight - 40;
  window.dysonChat.syncJump(el);
  console.assert(!jump.classList.contains("is-visible"), "dysonChat: jump hidden near the bottom");
  el.scrollTop = 0;
  el._dysonStick = false;
  jump.click();
  console.assert(el._dysonStick === true, "dysonChat: jump click re-pins stick");
  el.remove();
})();

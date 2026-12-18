(function () {
  "use strict";

  var reader = document.getElementById("reader");
  var contentEl = document.getElementById("content");
  var endHint = document.getElementById("endHint");
  var tocEl = document.getElementById("toc");
  var tocList = document.getElementById("tocList");
  var panel = document.getElementById("panel");
  var speedInput = document.getElementById("speed");
  var speedVal = document.getElementById("speedVal");
  var fontVal = document.getElementById("fontVal");
  var topmostChk = document.getElementById("topmost");
  var autoOpenChk = document.getElementById("autoopen");
  var pinBtn = document.getElementById("pinBtn");
  var followChk = document.getElementById("follow");
  var btnGear = document.getElementById("btnGear");
  var btnToc = document.getElementById("btnToc");

  var BATCH = 10;

  var state = { path: null, speed: 30, fontSize: 13, progress: 0, lastChapterId: null };
  var book = null;
  var chapters = [];
  var idToIndex = {};
  var loadedCount = 0;

  var paused = false;
  var manual = false;
  var manualTimer = null;
  var lastTs = 0;
  var selTimer = null;
  var panelOpen = false;
  var tocOpen = false;
  var dirty = false;
  var hasBook = false;
  var windowDragging = false;
  var escTimer = null;

  var lastActive = null;
  var scanAt = 0;

  function post(msg) {
    try { window.chrome.webview.postMessage(msg); } catch (e) { }
  }

  function clamp(v, a, b) { return Math.max(a, Math.min(b, v)); }
  function maxScroll() { return Math.max(0, reader.scrollHeight - reader.clientHeight); }

  function markDirty() { dirty = true; }
  function flush() {
    if (!dirty) return;
    dirty = false;
    if (hasBook) updateCurrentChapter();
    post({
      t: "state",
      data: {
        path: state.path,
        progress: state.progress,
        speed: state.speed,
        fontSize: state.fontSize,
        lastChapterId: state.lastChapterId
      }
    });
  }
  setInterval(flush, 1500);

  // ---------- 分章懒加载 ----------
  function renderBatch() {
    if (!book || loadedCount >= chapters.length) return false;
    var end = Math.min(loadedCount + BATCH, chapters.length);
    var frag = document.createDocumentFragment();
    for (var i = loadedCount; i < end; i++) {
      var ch = chapters[i];
      var sec = document.createElement("section");
      sec.className = "chapter";
      sec.id = ch.id;
      sec.dataset.idx = i;
      sec.innerHTML = ch.html || "";
      frag.appendChild(sec);
    }
    contentEl.appendChild(frag);
    loadedCount = end;
    return true;
  }

  function ensureLoaded(index) {
    var guard = 0;
    while (loadedCount <= index && loadedCount < chapters.length && guard < 500) {
      if (!renderBatch()) break;
      guard++;
    }
  }

  function fillViewport() {
    var guard = 0;
    while (book && loadedCount < chapters.length &&
           reader.scrollHeight <= reader.clientHeight * 2 && guard < 8) {
      if (!renderBatch()) break;
      guard++;
    }
  }

  function maybeLoadMore() {
    if (!book || loadedCount >= chapters.length) return;
    var remain = reader.scrollHeight - (reader.scrollTop + reader.clientHeight);
    if (remain < reader.clientHeight * 1.5) {
      if (renderBatch()) fillViewport();
    }
  }

  function chapterIndexById(id) {
    if (id == null) return -1;
    return idToIndex.hasOwnProperty(id) ? idToIndex[id] : -1;
  }

  // ---------- 载入书籍 ----------
  window.__loadBook = function (b) {
    hasBook = true;
    book = { meta: b.meta || {} };
    chapters = b.chapters || [];
    idToIndex = {};
    for (var i = 0; i < chapters.length; i++) idToIndex[chapters[i].id] = i;

    loadedCount = 0;
    lastActive = null;
    contentEl.innerHTML = "";

    buildToc(b.toc || []);

    state.path = b.meta && b.meta.path;
    var r = b.resume || {};
    state.speed = clamp(r.speed || 30, 5, 300);
    state.fontSize = clamp(r.fontSize || 13, 11, 28);
    state.lastChapterId = r.lastChapterId || null;
    state.progress = r.progress || 0;

    applyFont();
    speedInput.value = state.speed;
    speedVal.textContent = state.speed;

    paused = false;
    manual = false;
    lastTs = 0;
    endHint.classList.remove("show");

    renderBatch();
    fillViewport();

    if (panelOpen) { panelOpen = false; panel.classList.remove("show"); }
    if (tocOpen) { tocOpen = false; tocEl.classList.remove("show"); }
    deselect();

    requestAnimationFrame(function () {
      var idx = chapterIndexById(state.lastChapterId);
      if (idx >= 0) {
        ensureLoaded(idx);
        var sec = document.getElementById(state.lastChapterId);
        if (sec) reader.scrollTop = sec.offsetTop + (state.progress || 0) * sec.offsetHeight;
      } else {
        reader.scrollTop = 0;
        state.progress = 0;
      }
      updateCurrentChapter();
      fillViewport();
      markDirty();
    });
    setActiveByTarget(state.lastChapterId);
  };

  window.__setTopmost = function (v) { topmostChk.checked = !!v; };
  window.__setAutoOpen = function (v) { if (autoOpenChk) autoOpenChk.checked = !!v; };
  window.__setPinState = function (v) { if (pinBtn) pinBtn.textContent = v ? "解除钉住" : "钉住当前程序"; };
  window.__setPinPrompt = function (t) { if (pinBtn) pinBtn.textContent = t || "钉住当前程序"; };
  window.__setFollow = function (v) { if (followChk) followChk.checked = !!v; };

  function applyFont() {
    document.documentElement.style.setProperty("--fs", state.fontSize + "px");
    fontVal.textContent = state.fontSize;
  }

  function buildToc(toc) {
    tocList.innerHTML = "";
    toc.forEach(function (item) {
      var d = document.createElement("div");
      d.className = "toc-item lv" + Math.min(3, item.level || 0);
      d.textContent = item.title || "(无标题)";
      d.dataset.target = item.target;
      d.addEventListener("click", function () { gotoChapter(item.target); });
      tocList.appendChild(d);
    });
  }

  function gotoChapter(target) {
    var idx = chapterIndexById(target);
    if (idx >= 0) ensureLoaded(idx);
    var sec = document.getElementById(target);
    if (sec) reader.scrollTop = Math.max(0, sec.offsetTop - 2);
    state.lastChapterId = target;
    state.progress = 0;
    setActiveByTarget(target);
    endHint.classList.remove("show");
    paused = false;
    lastTs = 0;
    markDirty();
    fillViewport();
  }

  function setActiveByTarget(target) {
    if (lastActive === target) return;
    lastActive = target;
    var items = tocList.querySelectorAll(".toc-item");
    for (var i = 0; i < items.length; i++) {
      items[i].classList.toggle("active", items[i].dataset.target === target);
    }
  }

  function updateCurrentChapter() {
    if (!book) return;
    var top = reader.scrollTop + 1;
    var secs = contentEl.children;
    var found = null, frac = 0;
    for (var i = 0; i < secs.length; i++) {
      var s = secs[i];
      var so = s.offsetTop, sh = s.offsetHeight;
      if (top < so + sh || i === secs.length - 1) {
        found = s;
        frac = sh > 0 ? clamp((top - so) / sh, 0, 1) : 0;
        break;
      }
    }
    if (found) {
      state.lastChapterId = found.id;
      state.progress = frac;
      setActiveByTarget(found.id);
    }
    markDirty();
  }

  // ---------- 自动播放已关闭：仅支持滚轮手动滚动 ----------

  reader.addEventListener("scroll", function () {
    maybeLoadMore();
    var now = Date.now();
    if (now - scanAt > 250) { scanAt = now; updateCurrentChapter(); }
  }, { passive: true });

  // ---------- 滚轮手动控制 ----------
  reader.addEventListener("wheel", function () {
    if (paused) paused = false;
    manual = true;
    endHint.classList.remove("show");
    clearTimeout(manualTimer);
    manualTimer = setTimeout(function () { manual = false; lastTs = 0; }, 3000);
  }, { passive: true });

  // ---------- 键盘 ----------
  document.addEventListener("keydown", function (e) {
    if (e.code === "Space") { e.preventDefault(); togglePause(); }
    else if (e.key === "[") { setSpeed(state.speed - 5); }
    else if (e.key === "]") { setSpeed(state.speed + 5); }
    else if (e.key === "t" || e.key === "T") {
      topmostChk.checked = !topmostChk.checked;
      post({ t: "topmost", v: topmostChk.checked });
    }
    else if (e.key === "Escape") {
      if (!escTimer) {
        escTimer = setTimeout(function () { escTimer = null; flush(); post({ t: "exit" }); }, 1000);
      }
    }
    else if (e.ctrlKey && (e.key === "o" || e.key === "O")) { post({ t: "open" }); }
  });

  document.addEventListener("keyup", function (e) {
    if (e.key === "Escape" && escTimer) { clearTimeout(escTimer); escTimer = null; }
  });

  function togglePause() {
    paused = !paused;
    if (!paused) { lastTs = 0; endHint.classList.remove("show"); }
    markDirty();
  }
  function setSpeed(v) {
    state.speed = clamp(Math.round(v), 5, 300);
    speedInput.value = state.speed;
    speedVal.textContent = state.speed;
    markDirty();
  }

  speedInput.addEventListener("input", function () { setSpeed(parseInt(speedInput.value, 10)); });
  document.getElementById("fontDown").addEventListener("click", function () {
    state.fontSize = clamp(state.fontSize - 1, 11, 28); applyFont(); markDirty();
  });
  document.getElementById("fontUp").addEventListener("click", function () {
    state.fontSize = clamp(state.fontSize + 1, 11, 28); applyFont(); markDirty();
  });
  topmostChk.addEventListener("change", function () { post({ t: "topmost", v: topmostChk.checked }); });
  if (autoOpenChk) autoOpenChk.addEventListener("change", function () { post({ t: "autoopen", v: autoOpenChk.checked }); });
  if (followChk) followChk.addEventListener("change", function () { post({ t: "follow", v: followChk.checked }); });
  document.getElementById("openBtn").addEventListener("click", function () { post({ t: "open" }); });
  if (pinBtn) pinBtn.addEventListener("click", function () { post({ t: "pinpick" }); });
  document.getElementById("exitBtn").addEventListener("click", function () { flush(); post({ t: "exit" }); });

  // ---------- 选中态 ----------
  function selectNow() {
    document.body.classList.add("selected");
    clearTimeout(selTimer);
    selTimer = setTimeout(function () {
      if (!panelOpen && !tocOpen) document.body.classList.remove("selected");
    }, 4000);
  }
  function deselect() {
    if (!panelOpen && !tocOpen) document.body.classList.remove("selected");
  }
  window.addEventListener("blur", deselect);

  btnGear.addEventListener("click", function (e) {
    e.stopPropagation();
    panelOpen = !panelOpen;
    panel.classList.toggle("show", panelOpen);
    if (panelOpen) selectNow(); else deselect();
  });
  btnToc.addEventListener("click", function (e) {
    e.stopPropagation();
    tocOpen = !tocOpen;
    tocEl.classList.toggle("show", tocOpen);
    if (tocOpen) document.body.classList.add("selected"); else deselect();
  });
  panel.addEventListener("pointerdown", function (e) { e.stopPropagation(); });
  tocEl.addEventListener("pointerdown", function (e) { e.stopPropagation(); });

  // ---------- 拖动 vs 点击 ----------
  var down = false, dragging = false, onUi = false, sx = 0, sy = 0;
  function isUi(el) { return !!(el && el.closest && el.closest("#ui, #panel, #toc")); }

  document.addEventListener("pointerdown", function (e) {
    if (e.button !== 0) return;
    onUi = isUi(e.target);
    if (onUi) return;
    down = true;
    dragging = false;
    sx = e.clientX;
    sy = e.clientY;
  });

  document.addEventListener("pointermove", function (e) {
    if (!down || dragging) return;
    if (Math.abs(e.clientX - sx) > 4 || Math.abs(e.clientY - sy) > 4) {
      dragging = true;
      down = false;
      windowDragging = true;
      post({ t: "drag" });
    }
  });

  document.addEventListener("pointerup", function (e) {
    if (down && !dragging && !onUi) selectNow();
    down = false;
    dragging = false;
    windowDragging = false;

    if (isUi(e.target)) return;
    if (panelOpen) { panelOpen = false; panel.classList.remove("show"); }
    if (tocOpen) { tocOpen = false; tocEl.classList.remove("show"); }
  });

  window.addEventListener("beforeunload", flush);
})();

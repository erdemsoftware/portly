// Portly website: live app window, before / after tabs, scroll reveal, copy button, download links.
// No tracking and no third-party code; the only request goes to the GitHub API for version numbers and file links.
(function () {
  "use strict";
  var doc = document.documentElement;
  doc.classList.add("js");
  var reduce = window.matchMedia && window.matchMedia("(prefers-reduced-motion: reduce)").matches;
  var each = function (list, fn) { Array.prototype.forEach.call(list, fn); };

  // ---- the live app window: services start one after another, the log fills; "Start all" plays it again
  var app = document.querySelector("[data-app]");
  if (app) {
    var rows = app.querySelectorAll("[data-svc]");
    var lines = app.querySelectorAll("[data-line]");
    var count = app.querySelector("[data-app-count]");
    var label = { stopped: app.getAttribute("data-st-stopped"), starting: app.getAttribute("data-st-starting"), running: app.getAttribute("data-st-running") };
    var fmt = app.getAttribute("data-count") || "";
    var timers = [];
    var setRow = function (row, state) {
      var st = row.querySelector("[data-st]");
      st.className = "st" + (state === "running" ? " run" : state === "starting" ? " start" : "");
      st.textContent = label[state];
      row.querySelector("[data-tg]").classList.toggle("on", state !== "stopped");
    };
    var setCount = function (n) { if (count) count.textContent = fmt.replace("{n}", n).replace("{m}", rows.length); };
    var later = function (ms, fn) { timers.push(setTimeout(fn, ms)); };
    var play = function () {
      timers.forEach(clearTimeout);
      timers = [];
      each(rows, function (r) { setRow(r, "stopped"); });
      each(lines, function (l) { l.classList.add("hide"); });
      setCount(0);
      var t = 450;
      each(rows, function (r, i) {
        later(t, function () { setRow(r, "starting"); });
        t += 620;
        later(t, function () { setRow(r, "running"); if (lines[i]) lines[i].classList.remove("hide"); setCount(i + 1); });
        t += 140;
      });
      later(t + 380, function () { if (lines.length > rows.length) lines[lines.length - 1].classList.remove("hide"); });
    };
    var replay = app.querySelector("[data-app-replay]");
    if (replay) replay.addEventListener("click", play);
    if (!reduce) play();
  }

  // ---- before / after tabs (without JS both panels are shown one under the other)
  var tabs = document.querySelector("[data-tabs]");
  if (tabs) {
    var buttons = tabs.querySelectorAll("[data-tab]");
    var panels = tabs.querySelectorAll("[data-panel]");
    var show = function (name, focus) {
      each(buttons, function (b) {
        var on = b.getAttribute("data-tab") === name;
        b.setAttribute("aria-selected", on ? "true" : "false");
        b.tabIndex = on ? 0 : -1;
        if (on && focus) b.focus();
      });
      each(panels, function (p) { p.hidden = p.getAttribute("data-panel") !== name; });
    };
    each(buttons, function (b, i) {
      b.addEventListener("click", function () { show(b.getAttribute("data-tab")); });
      b.addEventListener("keydown", function (e) {
        if (e.key !== "ArrowRight" && e.key !== "ArrowLeft") return;
        var next = buttons[(i + (e.key === "ArrowRight" ? 1 : buttons.length - 1)) % buttons.length];
        show(next.getAttribute("data-tab"), true);
      });
    });
    show("after");
  }

  // ---- blocks fade in once while scrolling
  var items = document.querySelectorAll(".reveal");
  if ("IntersectionObserver" in window && !reduce) {
    var io = new IntersectionObserver(function (entries) {
      entries.forEach(function (e) { if (e.isIntersecting) { e.target.classList.add("in"); io.unobserve(e.target); } });
    }, { rootMargin: "0px 0px -6% 0px", threshold: 0.1 });
    each(items, function (el, i) { el.style.transitionDelay = (i % 3) * 60 + "ms"; io.observe(el); });
    // safety net: after the page opens and whenever scrolling stops, everything at or above the bottom of the screen is
    // shown, so a fast scroll or a jump to #features never leaves a block invisible
    var settle = function () {
      var vh = window.innerHeight || 800;
      each(items, function (el) { if (!el.classList.contains("in") && el.getBoundingClientRect().top < vh) el.classList.add("in"); });
    };
    var idle = 0;
    window.addEventListener("scroll", function () { clearTimeout(idle); idle = setTimeout(settle, 160); }, { passive: true });
    setTimeout(settle, 1200);
  } else {
    each(items, function (el) { el.classList.add("in"); });
  }

  // ---- copy the install command
  each(document.querySelectorAll("[data-copy]"), function (btn) {
    btn.addEventListener("click", function () {
      var text = document.querySelector(btn.getAttribute("data-copy")).textContent.trim();
      var label0 = btn.textContent;
      if (!navigator.clipboard) return;
      navigator.clipboard.writeText(text).then(function () {
        btn.textContent = btn.getAttribute("data-done") || "Copied";
        btn.classList.add("done");
        setTimeout(function () { btn.textContent = label0; btn.classList.remove("done"); }, 1800);
      }, function () {});
    });
  });

  // ---- the language switch remembers the choice, so the root page does not send the visitor back (see lang.js)
  each(document.querySelectorAll("[data-setlang]"), function (a) {
    a.addEventListener("click", function () {
      try { localStorage.setItem("portly-lang", a.getAttribute("data-setlang")); } catch (e) { /* ignore */ }
    });
  });

  // ---- downloads. Every link already works without this: Windows uses .../releases/latest/download/<file> (always the
  // newest stable file), macOS / Linux point to the current beta. When GitHub answers, the version numbers are filled in
  // and macOS / Linux move to the newest release that has their files; once that is a stable release, the "beta" tags go.
  if (!window.fetch) return;
  var REPO = "https://github.com/erdemsoftware/portly/releases/download/";
  var api = "https://api.github.com/repos/erdemsoftware/portly/releases";
  var get = function (url) {
    return fetch(url, { headers: { Accept: "application/vnd.github+json" } }).then(function (r) { return r.ok ? r.json() : null; });
  };
  var safeTag = function (t) { return /^v\d+\.\d+\.\d+(-[a-z]+\.\d+)?$/.test(t || ""); };

  get(api + "/latest").then(function (rel) {
    if (!rel || !safeTag(rel.tag_name)) return;
    each(document.querySelectorAll("[data-version]"), function (el) { el.textContent = rel.tag_name.slice(1); });
  }).catch(function () {});

  get(api + "?per_page=15").then(function (list) {
    if (!list || !list.length) return;
    var rel = list.filter(function (r) {
      return !r.draft && safeTag(r.tag_name) && (r.assets || []).some(function (a) { return a.name === "Portly-macos-arm64.dmg"; });
    })[0];
    if (!rel) return;
    var names = {};
    rel.assets.forEach(function (a) { names[a.name] = true; });
    each(document.querySelectorAll("[data-file]"), function (a) {
      var f = a.getAttribute("data-file");
      if (names[f]) a.href = REPO + rel.tag_name + "/" + f;
    });
    each(document.querySelectorAll("[data-beta-version]"), function (el) { el.textContent = rel.tag_name.slice(1); });
    if (!rel.prerelease) each(document.querySelectorAll(".tag.beta"), function (el) { el.hidden = true; });
  }).catch(function () {});
})();

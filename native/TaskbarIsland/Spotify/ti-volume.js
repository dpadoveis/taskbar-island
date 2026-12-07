// Taskbar Island — Spotify extras bridge (volume, up next, queue).
// Injected into Spotify's own UI (xpui.spa) by Taskbar Island when "Spotify extras" is switched on, and removed
// when it is switched off. It reads and moves Spotify's own volume slider, reads the play queue (titles, artists,
// covers), can jump to a track in it, reorder it and remove tracks from it. It talks to nothing but the Taskbar Island widget on this computer
// (ws://127.0.0.1:47853). Nothing else is read or sent.
(function () {
  "use strict";
  if (window.__taskbarIslandVolume) return;
  window.__taskbarIslandVolume = true;

  var PORT = 47853, MAX_NEXT = 5;
  var ws = null, last = -1, lastQueue = "";

  // ---------- volume ----------
  function slider() { return document.querySelector('[data-testid="volume-bar"] input[type="range"]'); }

  // The range input is rounded to 0.1 steps; the bar's CSS transform carries the exact value.
  function readVolume() {
    var bar = document.querySelector('[data-testid="volume-bar"] [style*="--progress-bar-transform"]');
    if (bar) {
      var m = /--progress-bar-transform:\s*([\d.]+)%/.exec(bar.getAttribute("style") || "");
      if (m) return Math.max(0, Math.min(1, parseFloat(m[1]) / 100));
    }
    var i = slider();
    return i ? parseFloat(i.value) : -1;
  }

  function setVolume(v) {
    var i = slider();
    if (!i || !(v >= 0 && v <= 1)) return;
    var setter = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, "value").set;
    i.step = "any";
    setter.call(i, String(v));
    i.dispatchEvent(new Event("input", { bubbles: true }));
    i.dispatchEvent(new Event("change", { bubbles: true }));
  }

  function sendVolume(force) {
    var v = readVolume();
    if (v < 0 || !ws || ws.readyState !== 1) return;
    if (!force && Math.abs(v - last) < 0.001) return;
    last = v;
    ws.send(JSON.stringify({ v: Math.round(v * 1000) / 1000 }));
  }

  // ---------- queue ----------
  // Spotify's player object (getQueue / getState / skipTo) lives in its React tree; found once, then reused.
  var player = null, lastSearch = 0;
  function isPlayer(o) { return o && typeof o === "object" && typeof o.getQueue === "function" && typeof o.skipTo === "function"; }
  function findPlayer() {
    if (player) return player;
    var now = Date.now();
    if (now - lastSearch < 5000) return null;
    lastSearch = now;
    var key = null, el = null, all = document.querySelectorAll("body, body *");
    for (var i = 0; i < all.length && !key; i++) {
      var ks = Object.keys(all[i]);
      for (var j = 0; j < ks.length; j++) if (ks[j].indexOf("__reactContainer$") === 0) { key = ks[j]; el = all[i]; break; }
    }
    if (!key) return null;
    var stack = [el[key]], seen = 0;
    while (stack.length && seen < 80000) {
      var f = stack.pop(); seen++;
      if (!f) continue;
      var p = f.memoizedProps;
      if (p && isPlayer(p.playerAPI)) { player = p.playerAPI; break; }
      var s = f.memoizedState, n = 0;
      while (s && n < 20) {
        var d = s.memoizedState && s.memoizedState.deps;
        if (d) for (var k = 0; k < d.length; k++) if (isPlayer(d[k])) { player = d[k]; break; }
        if (player) break;
        s = s.next; n++;
      }
      if (player) break;
      if (f.child) stack.push(f.child);
      if (f.sibling) stack.push(f.sibling);
    }
    return player;
  }

  function image(t) {
    var imgs = (t && t.images) || [], best = null;
    for (var i = 0; i < imgs.length; i++) {
      var im = imgs[i];
      if (!im || !im.url) continue;
      if (im.label === "small") { best = im; break; }
      if (!best || (im.width && best.width && im.width < best.width)) best = im;
    }
    var url = best ? best.url : (t && t.metadata && (t.metadata.image_small_url || t.metadata.image_url)) || "";
    var m = /^spotify:image:([0-9a-f]+)$/.exec(url);
    return m ? "https://i.scdn.co/image/" + m[1] : (/^https:\/\//.test(url) ? url : "");
  }

  function brief(t) {
    if (!t || !t.uri || !/^spotify:(track|episode|local):/.test(t.uri)) return null;
    var artists = (t.artists || []).map(function (a) { return a && a.name; }).filter(Boolean).join(", ");
    var d = t.duration; d = typeof d === "number" ? d : (d && d.milliseconds) || 0;
    return {
      n: t.name || (t.metadata && t.metadata.title) || "",
      a: artists || (t.metadata && t.metadata.artist_name) || "",
      i: image(t), u: t.uri, id: t.uid || "", d: Math.round(d / 1000),
    };
  }

  function sendQueue(force) {
    if (!ws || ws.readyState !== 1) return;
    var p = findPlayer();
    if (!p) return;
    Promise.all([p.getQueue(), Promise.resolve(p.getState ? p.getState() : null)]).then(function (r) {
      var q = r[0] || {}, st = r[1] || {}, next = [], seen = {};
      var list = (q.queued || []).concat(q.nextUp || []);
      for (var i = 0; i < list.length && next.length < MAX_NEXT; i++) {
        var b = brief(list[i]);
        if (!b || seen[b.id + b.u]) continue;
        seen[b.id + b.u] = 1; next.push(b);
      }
      var prevs = st.previousItems || q.previous || [], prev = null;
      for (var j = prevs.length - 1; j >= 0 && !prev; j--) prev = brief(prevs[j]);
      var msg = JSON.stringify({ q: { prev: prev, next: next } });
      if (!force && msg === lastQueue) return;
      lastQueue = msg;
      if (ws && ws.readyState === 1) ws.send(msg);
    }).catch(function () { });
  }

  function skipTo(m) {
    var p = findPlayer();
    if (!p || !m || typeof m.u !== "string") return;
    try { p.skipTo({ uri: m.u, uid: m.id || undefined }); } catch (_) { }
    setTimeout(function () { sendQueue(true); }, 700);
  }

  // drag to reorder in the card: put a track before / after another one
  function move(m) {
    var p = findPlayer();
    if (!p || !m || typeof m.u !== "string" || typeof p.reorderQueue !== "function") return;
    var anchor = m.before || m.after;
    if (!anchor || typeof anchor.u !== "string") return;
    var where = {}; where[m.before ? "before" : "after"] = { uri: anchor.u, uid: anchor.id || undefined };
    try {
      Promise.resolve(p.reorderQueue([{ uri: m.u, uid: m.id || undefined }], where))
        .then(function () { setTimeout(function () { sendQueue(true); }, 250); }, function () { sendQueue(true); });
    } catch (_) { sendQueue(true); }
  }

  // the x on a row in the card: take that track out of the queue
  function remove(m) {
    var p = findPlayer();
    if (!p || !m || typeof m.u !== "string" || typeof p.removeFromQueue !== "function") return;
    try {
      Promise.resolve(p.removeFromQueue([{ uri: m.u, uid: m.id || undefined }]))
        .then(function () { setTimeout(function () { sendQueue(true); }, 250); }, function () { sendQueue(true); });
    } catch (_) { sendQueue(true); }
  }

  // ---------- link to the widget ----------
  function connect() {
    try {
      ws = new WebSocket("ws://127.0.0.1:" + PORT + "/spotify-volume");
      ws.onopen = function () { sendVolume(true); lastQueue = ""; sendQueue(true); };
      ws.onmessage = function (e) {
        try {
          var m = JSON.parse(e.data);
          if (typeof m.set === "number") { setVolume(m.set); setTimeout(function () { sendVolume(true); }, 60); }
          if (m.get) { sendVolume(true); sendQueue(true); }
          if (m.skip) skipTo(m.skip);
          if (m.move) move(m.move);
          if (m.remove) remove(m.remove);
        } catch (_) { }
      };
      ws.onclose = function () { ws = null; setTimeout(connect, 3000); };
      ws.onerror = function () { try { ws.close(); } catch (_) { } };
    } catch (_) { setTimeout(connect, 3000); }
  }

  setInterval(function () { try { sendVolume(false); } catch (_) { } }, 400);
  setInterval(function () { try { sendQueue(false); } catch (_) { } }, 1500);
  connect();
})();

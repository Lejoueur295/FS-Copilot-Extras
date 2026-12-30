// Added by FenixSync to the Fenix tablet page in the cockpit. Plain old JavaScript: the simulator's browser is
// old.
(function () {
  if (window.__fsc) return; window.__fsc = true;
  var mine = false, down = null, scrolledAt = 0, queue = [], busy = false, last = '', ws = null;
  var target = (/[?&]target=([\w-]+)/.exec(location.search) || [])[1] || '';
  // Fenix takes the target out of the address, so a page loaded again has lost it.
  try { if (/^sim-/.test(target)) sessionStorage.setItem('fsc-target', target); else target = sessionStorage.getItem('fsc-target') || target; } catch (x) { }
  // Which cockpit tablet this page stands for. An ordinary browser is the captain's, Fenix gives it a FAP and an
  // MCDU too.
  function slot() {
    if (/^#\/fap\b/.test(location.hash)) return 'sim-fap';
    if (/^#\/mcdu\b/.test(location.hash)) return '';
    return /^sim-/.test(target) ? target : 'sim-capt';
  }
  // Settings hold each pilot's own accounts, signing in, importing and rebooting stay on the PC that pressed it.
  var PRIVATE = /\/(settings|lock|boot)\b/, OWN = /simbrief|import|sign ?in|sign ?out|log ?in|log ?out|navigraph|reboot|refresh/i;
  var TAB = /(^|\s)(active-tab|tab-selected|section-selected|category--active|chart-provider-btn-active)(\s|$)/;
  function send(o) { if (ws && ws.readyState === 1) ws.send(JSON.stringify(o)); }
  function note(s) { send({ t: 'log', v: s }); }
  function cls(e) { var c = e.className; return typeof c === 'string' ? c : c && c.baseVal || ''; }
  function text(e) { return ((e.getAttribute && (e.getAttribute('data-skbtn') || e.getAttribute('src'))) || e.textContent || '').replace(/\s+/g, ' ').trim().slice(0, 60); }
  // Fenix puts its charging screen in and out of the page, for each pilot's battery: it never counts.
  function charging(e) { return /charging-container/.test(cls(e)); }
  function lies(e) { for (; e && e !== document.body; e = e.parentElement) if (charging(e)) return true; return false; }
  function twin(s, e) { return s.tagName === e.tagName && !charging(s); }
  function path(e, top) {
    var p = [];
    while (e && e !== document.body && e !== top && e.parentElement) { var n = 0, s = e; while ((s = s.previousElementSibling)) if (twin(s, e)) n++; p.unshift(e.tagName + ':' + n); e = e.parentElement; }
    return p.join('>');
  }
  // The same, counted from the part of Fenix's page it's in: what is around that part differs between the cockpit,
  // a browser and the other pilot's tablet.
  function spot(e) {
    for (var a = e; a && a !== document.body; a = a.parentElement)
      if (a.tagName.indexOf('-') > 0 && document.getElementsByTagName(a.tagName).length === 1) return a.tagName + '>' + path(e, a);
    return '';
  }
  function describe(e) { return { q: spot(e), x: text(e), g: e.tagName }; }
  function plain(s) { return s.replace(/[\d.,:]+/g, '#'); }
  function walk(e, parts) {
    for (var i = 0; e && i < parts.length; i++) {
      var a = parts[i].split(':'), n = +a[1], c = e.firstElementChild;
      while (c) { if (c.tagName === a[0] && !charging(c) && n-- === 0) break; c = c.nextElementSibling; }
      e = c;
    }
    return e;
  }
  function find(d) {
    function ok(e) { return e && plain(text(e)) === plain(d.x) ? e : null; }
    var e = null;
    if (d.q) {
      var at = d.q.indexOf('>'), part = document.getElementsByTagName(d.q.slice(0, at)), rest = d.q.slice(at + 1);
      if (part.length === 1) e = ok(walk(part[0], rest ? rest.split('>') : []));
    }
    if (!e && d.p) e = ok(walk(document.body, d.p.split('>')));
    if (e) return e;
    if (!d.x) return null;
    var all = document.getElementsByTagName(d.g), hit = null;
    for (var j = 0; j < all.length; j++) if (text(all[j]) === d.x && all[j].getClientRects().length) { if (hit) return null; hit = all[j]; }
    return hit;
  }
  function rel(e, ev) { var r = e.getBoundingClientRect(); return [r.width ? (ev.clientX - r.left) / r.width : .5, r.height ? (ev.clientY - r.top) / r.height : .5]; }
  function hidden(e) { for (; e && e !== document.body; e = e.parentElement) if (/import-sb-zone/.test(cls(e))) return true; return false; }
  function button(e) { for (var n = 0; e && n < 4; n++, e = e.parentElement) { var t = text(e); if (t.length > 1 && t.length < 40) return t; } return ''; }

  // ---------------------------------------------------------------- what this pilot does
  addEventListener('mousedown', function (ev) { if (mine) return; var e = ev.target; down = { charging: lies(e), e: e, d: describe(e), at: rel(e, ev), x: ev.clientX, y: ev.clientY, route: location.hash, own: OWN.test(button(e)) || hidden(e), move: [] }; }, true);
  addEventListener('mousemove', function (ev) { if (!mine && down && (Math.abs(ev.clientX - down.x) > 8 || Math.abs(ev.clientY - down.y) > 8 || down.move.length)) down.move.push(rel(down.e, ev)); }, true);
  addEventListener('mouseup', function (ev) {
    if (mine || !down) return; var d = down; down = null; scrolledAt = Date.now();
    if (PRIVATE.test(d.route) || d.own || d.charging) { send({ t: 'touch' }); return; }
    if (d.move.length) { var m = d.move, step = Math.ceil(m.length / 12); m = m.filter(function (_, i) { return i % step === 0 || i === m.length - 1; }); send({ t: 'c', d: d.d, at: d.at, m: m }); }
    else send({ t: 'c', d: d.d, at: d.at });
  }, true);
  addEventListener('wheel', function () { if (!mine) scrolledAt = Date.now(); }, true);
  var scrollTimer = null;
  addEventListener('scroll', function (ev) {
    var e = ev.target; if (mine || Date.now() - scrolledAt > 1500 || !e.scrollHeight || PRIVATE.test(location.hash)) return;
    clearTimeout(scrollTimer); scrollTimer = setTimeout(function () { send({ t: 's', d: describe(e), at: [e.scrollLeft / Math.max(1, e.scrollWidth - e.clientWidth), e.scrollTop / Math.max(1, e.scrollHeight - e.clientHeight)] }); }, 200);
  }, true);
  addEventListener('input', function (ev) {
    var e = ev.target; if (mine || ev.isTrusted === false || e.type === 'password' || PRIVATE.test(location.hash) || e.value === undefined) return;
    send({ t: 'i', d: describe(e), v: String(e.value).slice(0, 500) });
  }, true);

  // ---------------------------------------------------------------- what the other pilot did
  function fire(e, type, x, y) {
    var o = { bubbles: true, cancelable: true, view: window, clientX: x, clientY: y, button: 0, buttons: /down|move/.test(type) ? 1 : 0, detail: 1 }, ev;
    if (type.indexOf('pointer') === 0) { if (!window.PointerEvent) return; o.pointerId = 1; o.pointerType = 'mouse'; o.isPrimary = true; ev = new PointerEvent(type, o); } else ev = new MouseEvent(type, o);
    mine = true; try { e.dispatchEvent(ev); } finally { mine = false; }
  }
  function quietKeyboard() { try { window.parent.postMessage({ command: 'FSC_REPLAY' }, '*'); } catch (x) { } }
  function click(e, at, move, done) {
    var r = e.getBoundingClientRect(), pt = function (a) { return [r.left + r.width * a[0], r.top + r.height * a[1]]; }, p = pt(at);
    quietKeyboard(); fire(e, 'pointerdown', p[0], p[1]); fire(e, 'mousedown', p[0], p[1]);
    var i = 0; (function next() {
      if (move && i < move.length) { p = pt(move[i++]); fire(e, 'pointermove', p[0], p[1]); fire(e, 'mousemove', p[0], p[1]); setTimeout(next, 25); return; }
      fire(e, 'pointerup', p[0], p[1]); fire(e, 'mouseup', p[0], p[1]); if (!move) fire(e, 'click', p[0], p[1]); done();
    })();
  }
  function act(o, e, done) {
    if (o.t === 'c') return click(e, o.at, o.m, done);
    mine = true;
    try {
      if (o.t === 's') { e.scrollLeft = o.at[0] * Math.max(0, e.scrollWidth - e.clientWidth); e.scrollTop = o.at[1] * Math.max(0, e.scrollHeight - e.clientHeight); }
      if (o.t === 'i') {
        var proto = e.tagName === 'TEXTAREA' ? HTMLTextAreaElement : e.tagName === 'SELECT' ? HTMLSelectElement : HTMLInputElement;
        Object.getOwnPropertyDescriptor(proto.prototype, 'value').set.call(e, o.v);
        e.dispatchEvent(new Event('input', { bubbles: true })); e.dispatchEvent(new Event('change', { bubbles: true }));
      }
    } finally { setTimeout(function () { mine = false; done(); }, 0); }
  }
  // In order, and each one waits a little for its page to finish loading.
  function pump() {
    if (busy || !queue.length) return; busy = true;
    var o = queue.shift(), until = Date.now() + 1800, end = function () { busy = false; setTimeout(pump, 30); };
    (function look() {
      var e = PRIVATE.test(location.hash) ? null : find(o.d);
      if (e) { try { act(o, e, end); } catch (x) { note('click failed: ' + x.message); end(); } return; }
      if (Date.now() < until && !PRIVATE.test(location.hash)) { setTimeout(look, 120); return; }
      note('not found here: "' + o.d.x.slice(0, 30) + '"'); end();
    })();
  }

  // ---------------------------------------------------------------- open page and tab
  function tabs() {
    var out = [], all = document.querySelectorAll('.active-tab,.tab-selected,.section-selected,.category--active,.chart-provider-btn-active');
    for (var i = 0; i < all.length && out.length < 8; i++) if (all[i].getClientRects().length) out.push(JSON.stringify({ q: spot(all[i]), x: text(all[i]), g: all[i].tagName }));
    return out;
  }
  function go(m) {
    if (PRIVATE.test(m.route)) return;
    var moved = location.hash !== m.route; if (moved) location.hash = m.route;
    setTimeout(function () {
      m.tabs.forEach(function (s) { var d = JSON.parse(s), e = find(d); if (e && !TAB.test(cls(e))) { quietKeyboard(); click(e, [.5, .5], null, function () { }); } });
    }, moved ? 1200 : 0);
  }
  setInterval(function () {
    if (ws && ws.slot !== slot()) { ws.slot = slot(); ws.close(); return; }
    var o = { t: 'r', route: location.hash, tabs: tabs(), own: PRIVATE.test(location.hash) }, s = JSON.stringify(o);
    if (s !== last && ws && ws.readyState === 1) { last = s; ws.send(s); }
  }, 300);
  (function connect() {
    var as = slot(); if (!as) { ws = null; setTimeout(connect, 300); return; }
    ws = new WebSocket('ws://' + location.host + '/fsc-ws?target=' + as); ws.slot = as;
    ws.onopen = function () { last = ''; };
    ws.onmessage = function (m) { var o = JSON.parse(m.data); if (o.t === 'go') go(o); else if (o.t === 'again') last = ''; else { queue.push(o); if (queue.length > 200) queue.shift(); pump(); } };
    ws.onclose = function () { setTimeout(connect, ws && ws.slot !== as ? 50 : 2000); };
  })();
})();

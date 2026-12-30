// FenixSync: shows the Fenix tablet through FenixSync (port 8093) while it runs, otherwise straight from Fenix.
(function () {
    const FENIX = 'http://localhost:8083', SYNC = 'http://localhost:8093';
    if (window.__fscEfb || ['captain', 'fo', 'fap'].indexOf(window.target) < 0) return;
    window.__fscEfb = true;
    let alive = false, missed = 0, replayAt = 0;
    const frame = () => document.getElementById('iframe');
    const point = () => {
        const f = frame(); if (!f) return;
        const src = f.getAttribute('src') || '', from = alive ? FENIX : SYNC, to = alive ? SYNC : FENIX;
        if (src.indexOf(from + '/') === 0) { console.log('[FenixSync] tablet through ' + to); f.src = to + src.slice(from.length); }
    };
    // Asking a closed FenixSync takes the simulator over 2 seconds and holds up everything the tablets load
    // meanwhile: asked every 2 seconds by all three, they never got past LOADING. So only the captain's tablet
    // asks, and rarely while it's closed, the other two read what it found.
    const UP = 'L:FSC_TABLET_SYNC', OPEN = 2000, CLOSED = 15000;
    const found = up => { if (alive !== up) { alive = up; point(); } };
    const ping = () => {
        const x = new XMLHttpRequest(); x.open('GET', SYNC + '/fsc-ping', true); x.timeout = 4000;
        const next = up => { SimVar.SetSimVarValue(UP, 'number', up ? 1 : 0); found(up); setTimeout(ping, up ? OPEN : CLOSED); };
        // Refused means FenixSync is closed. Slow only means the tablet is busy loading.
        const bad = n => next(alive && (missed += n) < 6);
        x.onload = () => { if (x.status !== 200) return bad(2); missed = 0; next(true); };
        x.onerror = () => bad(2); x.ontimeout = () => bad(1); x.send();
    };
    window.addEventListener('message', ev => {
        const f = frame(), m = ev.data;
        if (ev.origin !== SYNC || !f || ev.source !== f.contentWindow || !m) return;
        if (m.command === 'FSC_REPLAY') { replayAt = Date.now(); return; }
        // The other pilot clicked a text field: don't take this pilot's keyboard.
        if (m.command === 'FOCUS' && Date.now() - replayAt < 800) return;
        // The host only answers Fenix's own address, so values are answered here.
        const answer = o => ev.source.postMessage(o, SYNC), wrong = e => answer({ id: m.id, type: 'simvar:error', error: String(e) });
        if (m.type === 'simvar:get') { try { answer({ id: m.id, type: 'simvar:get:response', value: SimVar.GetSimVarValue(m.name, m.unit) }); } catch (e) { wrong(e); } return; }
        if (m.type === 'simvar:set') { SimVar.SetSimVarValue(m.name, m.unit, m.value).then(() => answer({ id: m.id, type: 'simvar:set:response', ok: true }), wrong); return; }
        window.dispatchEvent(new MessageEvent('message', { data: m, origin: FENIX, source: ev.source }));
    });
    new MutationObserver(point).observe(document.documentElement, { childList: true, subtree: true, attributes: true, attributeFilter: ['src'] });
    if (window.target === 'captain') ping();
    else setInterval(() => found(SimVar.GetSimVarValue(UP, 'number') === 1), 1000);
})();

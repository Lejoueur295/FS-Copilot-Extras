/**
 * Remote pilot pointer overlay.
 *
 * Draws where the other pilot is pointing on this screen and pulses on their clicks, so a shared
 * cockpit feels like a real crew looking at the same displays. Positions arrive from the host app
 * (the peer sends {"type":"interact", ... x, y, from}); this class never listens to local input.
 *
 * Kept in hook.js on purpose: VCockpit.js is a copy of the stock simulator file and should stay
 * as close to the original as possible.
 */
class RemotePointer {
    /**
     * @param {HTMLElement} root screen root element the pointer is drawn into
     */
    constructor(root) {
        this._root = root;
        this._el = null;
        this._label = null;
        this._ring = null;
        this._hideTimer = null;
        this._hideDelayMs = 2500;
        this.key = null;        // () => this screen's key: DU_A350_n screens draw the A350's cursors
        this._style = null;
    }

    // The A350's cursors: the F/O's (a circle around a cross) on the F/O's own screens and the right half of the
    // lower centre screen (the F/O's MFD), the captain's (two chevrons) on all the others. As in the aircraft, a
    // screen shows it only once it has been clicked (the FMS from the start): until then the other pilot's pointer
    // is a plain arrow.
    static screenCode(key, x) {
        const m = /^DU_A3([58])0_(\d)$/.exec(String(key || ''));
        if (!m) return 0;
        const n = +m[2];
        // A380: ND captain, ND F/O, SD, MFD captain, MFD F/O, each pilot with a whole MFD.
        if (m[1] === '8') return 800 + n;
        return n === 4 ? (x >= 0.5 ? 42 : 41) : n * 10;
    }

    static sideOf(code) { return code === 20 || code === 60 || code === 42 || code === 802 || code === 805 ? 'fo' : 'cpt'; }

    // The aircraft gives every click on this PC to this PC's pilot, a replayed one too: the other pilot's click
    // would move this pilot's cursor to their screen and leave it there. The screen of this pilot's own last click
    // is kept, and put back after each replayed click.
    static ownVar() {
        let fo = false;
        try { fo = Math.round(SimVar.GetSimVarValue('L:INI_PREFERRED_SEAT', 'number')) === 1; } catch (e) { }
        return fo ? 'L:INI_FO_CURSOR_SCREEN' : 'L:INI_CPT_CURSOR_SCREEN';
    }

    // The aircraft also draws the other pilot's cursor, stuck where it last was. We draw the moving one, so the
    // stuck one has to go, but only while they're really there. On the A380 0 takes it away, unless this pilot is
    // using the other side's screens. We used to put it on 3, on the A350 that's the upper ECAM.
    static parkOther() {
        if (window.__fscParkTimer) return;
        window.__fscParkTimer = setInterval(() => {
            if (!RemotePointer._since('L:FSC_REMOTE_AT', 30000) || RemotePointer._since('L:FSC_OTHER_SIDE_AT', 20000)) return;
            const other = RemotePointer.ownVar() === 'L:INI_CPT_CURSOR_SCREEN' ? 'L:INI_FO_CURSOR_SCREEN' : 'L:INI_CPT_CURSOR_SCREEN';
            if (RemotePointer._get(other) !== 0) try { SimVar.SetSimVarValue(other, 'number', 0); } catch (e) { }
        }, 250);
    }

    // The A350 needs its cursor for clicks: with 0 the next one only brings it back, with an animation. So there it
    // stays on, and we move it just below the screen, out of sight. This pilot's own mouse moves the same cursor on
    // the other side's screens: that one is hidden too while the other pilot's mouse is on that screen.
    static hideOther(instrument, key, moves) {
        const other = (x) => { const slot = RemotePointer.slotOf(key(), x); return !!slot && slot.name !== RemotePointer.ownVar(); };
        let hide = false, moved = true, down = false, busy = 0, ownAt = 0, x = 0.75;
        const away = () => {
            if (!hide || !moved || Date.now() < busy) return;
            const r = instrument.getBoundingClientRect();
            const target = document.elementFromPoint(r.left + x * r.width, r.top + r.height / 2);
            if (!target || !instrument.contains(target)) return;
            moved = false;
            put(target, r.left + x * r.width, r.top + r.height * 1.3);
        };
        const put = (target, px, py) => {
            const ev = new MouseEvent('mousemove', {bubbles: true, cancelable: true, composed: true, view: window,
                clientX: Math.round(px), clientY: Math.round(py)});
            ev.selfEmit = ev.fscAway = true;
            target.dispatchEvent(ev);
        };
        const seen = (ev) => {
            if (ev.fscAway || !instrument.contains(ev.target)) return;
            const r = instrument.getBoundingClientRect();
            const at = (ev.clientX - r.left) / (r.width || 1);
            // Not during a click: the aircraft handles it a moment later, at the place the mouse is then.
            const now = Date.now();
            if (ev.type === 'mouseup' && down) { busy = now + 130; down = false; }
            if (!other(at)) return;
            if (ev.type === 'mousedown') {
                down = true;
                if (!ev.selfEmit && hide) put(ev.target, ev.clientX, ev.clientY);   // back under the mouse first
            }
            if (down) busy = now + 1500;
            if (!ev.selfEmit) ownAt = now;
            if (now >= busy && hide && !ev.selfEmit && ev.type === 'mousemove') {
                // The aircraft doesn't get this one, or the circle shows for a frame at every move. The other pilot does.
                ev.stopPropagation();
                if (moves) moves(ev);
                return;
            }
            moved = true;
            if (now >= busy) setTimeout(away, 0);
        };
        ['mousemove', 'mousedown', 'mouseup'].forEach((type) => document.addEventListener(type, seen, true));
        window.__fscParkTimer = setInterval(() => {
            x = /_4$/.test(key()) ? (other(0.75) ? 0.75 : 0.25) : 0.5;
            const theirs = RemotePointer._get('L:FSC_REMOTE_ON') === RemotePointer.screenCode(key(), x);
            hide = other(x) && RemotePointer._since('L:FSC_REMOTE_AT', 30000) && (theirs || Date.now() - ownAt > 20000);
            away();
        }, 250);
    }

    // Whose cursor a click here takes, and its number: 1 is the ND, 2 the FMS. The A350 only, and only the screens
    // that belong to one side.
    static slotOf(key, x) {
        const at = {10: ['CPT', 1], 20: ['FO', 1], 41: ['CPT', 2], 42: ['FO', 2]}[RemotePointer.screenCode(key, x)];
        return at ? {name: 'L:INI_' + at[0] + '_CURSOR_SCREEN', no: at[1]} : null;
    }

    // In the A350 the first click on a screen without the cursor only brings the cursor there, the next one does
    // something. Clicks from both pilots move the cursors here, so before the other pilot's click it's put where
    // they had it.
    static makeReady(key, m) {
        const slot = RemotePointer.slotOf(key, Pointer.startX(m));
        if (!slot) return;
        const set = (name, v) => { try { SimVar.SetSimVarValue(name, 'number', v); } catch (e) { } };
        if (slot.name === RemotePointer.ownVar()) {
            // on this pilot's side it always works, repeatOwn does the same over there
            if (!RemotePointer._get('L:FSC_OWN_CURSOR')) set('L:FSC_OWN_CURSOR', RemotePointer._get(slot.name));
            set(slot.name, slot.no);
            return;
        }
        const had = RemotePointer._get('L:FSC_THEIR_CURSOR') || 2;
        set(slot.name, had === slot.no ? slot.no : 0);
        set('L:FSC_THEIR_CURSOR', slot.no);
    }

    // This pilot's click on a screen of the other side always works over there. Here it's lost when the cursor was
    // on another screen, so it's made once more, with the cursor in place (it has to be there before the press).
    static repeatOwn(key, m, pointer) {
        const slot = RemotePointer.slotOf(key, m.nx);
        if (!slot || slot.name === RemotePointer.ownVar() || RemotePointer.cursorAtDown === slot.no) return;
        try { SimVar.SetSimVarValue(slot.name, 'number', slot.no); } catch (e) { }
        setTimeout(() => { try { pointer._replayPress(m, () => { }); } catch (e) { } }, 100);
    }

    // Session over: the next pilot starts with their cursor on the FMS again.
    static forget() {
        ['L:FSC_THEIR_CURSOR', 'L:FSC_REMOTE_CURSOR', 'L:FSC_REMOTE_AT', 'L:FSC_REMOTE_ON'].forEach((name) => {
            try { if (RemotePointer._get(name)) SimVar.SetSimVarValue(name, 'number', 0); } catch (e) { }
        });
    }

    // Every display is its own page, so they tell each other through these. In seconds: the sim reads a value as big
    // as Date.now() back as 0.
    static _mark(name) {
        const now = Date.now();
        if (now - (RemotePointer[name] || 0) < 500) return;
        RemotePointer[name] = now;
        try { SimVar.SetSimVarValue(name, 'number', now / 1000); } catch (e) { }
    }

    static _since(name, ms) {
        let at = 0;
        try { at = SimVar.GetSimVarValue(name, 'number') * 1000; } catch (e) { }
        return at > 0 && Math.abs(Date.now() - at) < ms;
    }

    // This pilot's own mouse, looked at only to know whose screens it's on.
    static watchOwn(instrument, key) {
        const seen = (ev) => {
            if (ev.selfEmit || ev.isTrusted === false || !instrument.contains(ev.target)) return;
            const r = instrument.getBoundingClientRect();
            const code = RemotePointer.screenCode(key(), (ev.clientX - r.left) / (r.width || 1));
            const own = RemotePointer.ownVar() === 'L:INI_FO_CURSOR_SCREEN' ? 'fo' : 'cpt';
            if (code && RemotePointer.sideOf(code) !== own) RemotePointer._mark('L:FSC_OTHER_SIDE_AT');
            if (ev.type !== 'mousedown') return;
            const slot = RemotePointer.slotOf(key(), (ev.clientX - r.left) / (r.width || 1));
            RemotePointer.cursorAtDown = slot ? RemotePointer._get(slot.name) : 0;
        };
        document.addEventListener('mousemove', seen, true);
        document.addEventListener('mousedown', seen, true);
    }

    static _get(name) { try { return Math.round(SimVar.GetSimVarValue(name, 'number')); } catch (e) { return 0; } }

    // After this pilot's own click: the aircraft moves the cursor a little later, so the value is watched for a
    // second and the last one kept, unless one of the other pilot's clicks came in.
    static rememberOwn() {
        const name = RemotePointer.ownVar();
        let left = 10;
        const tick = () => {
            if (RemotePointer._since('L:FSC_REPLAY_AT', 1500)) return;
            const v = RemotePointer._get(name);
            if (v > 0) try { SimVar.SetSimVarValue('L:FSC_OWN_CURSOR', 'number', v); } catch (e) { }
            if (--left > 0) setTimeout(tick, 100);
        };
        setTimeout(tick, 100);
    }

    // After a replayed click: whenever the cursor leaves this pilot's screen in the next 1.5 s, it's put back.
    static restoreOwn() {
        try { SimVar.SetSimVarValue('L:FSC_REPLAY_AT', 'number', Date.now() / 1000); } catch (e) { }
        const name = RemotePointer.ownVar();
        let left = 15;
        const tick = () => {
            const want = RemotePointer._get('L:FSC_OWN_CURSOR');
            if (want > 0 && RemotePointer._get(name) !== want) try { SimVar.SetSimVarValue(name, 'number', want); } catch (e) { }
            if (--left > 0) setTimeout(tick, 100);
        };
        setTimeout(tick, 100);
    }

    // The other pilot clicked here: this screen (or MFD half) now has their cursor.
    static select(key, x) {
        const code = RemotePointer.screenCode(key, x);
        if (code) try { SimVar.SetSimVarValue('L:FSC_REMOTE_CURSOR', 'number', code); } catch (e) { }
    }

    // Any press selects the screen, a drag too (it starts with one). Typed keys don't.
    static selectBy(key, m) {
        if (m.k === 'press' && !Pointer.isKey(m) && !Pointer.isText(m)) RemotePointer.select(key, m.nx);
        else if (m.k === 'drag' && m.path && m.path.length) RemotePointer.select(key, m.path[0][1]);
    }

    _wantedStyle(x) {
        const key = this.key ? this.key() : '';
        const code = RemotePointer.screenCode(key, x);
        if (!code) return 'arrow';
        let selected = 0;
        try { selected = Math.round(SimVar.GetSimVarValue('L:FSC_REMOTE_CURSOR', 'number')); } catch (e) { }
        // No click yet: the A350's cursors start on the FMS.
        if (!selected && (code === 41 || code === 42)) selected = code;
        if (selected !== code) return 'arrow';
        // The A380's own cursors (two corners) on its displays, the A350's elsewhere.
        return RemotePointer.sideOf(code) + (code >= 800 ? '380' : '');
    }

    /**
     * @param {string} label name of the pilot the pointer belongs to
     * @param {number} x normalized [0..1] position inside the screen
     * @param {number} y normalized [0..1] position inside the screen
     * @param {string} [type] mousemove, mousedown, mouseup (clicks are animated)
     */
    update(label, x, y, type) {
        if (typeof x !== 'number' || typeof y !== 'number') return;
        RemotePointer._mark('L:FSC_REMOTE_AT');
        const on = RemotePointer.screenCode(this.key ? this.key() : '', x);
        if (on && RemotePointer._get('L:FSC_REMOTE_ON') !== on) try { SimVar.SetSimVarValue('L:FSC_REMOTE_ON', 'number', on); } catch (e) { }

        const style = this._wantedStyle(x);
        if (this._el && (this._style !== style || (style.endsWith('380') && this._k !== RemotePointer.tune('L:FSC_CURSOR_SCALE', 1)))) {
            if (this._el.parentNode) this._el.parentNode.removeChild(this._el);
            this._el = null;
        }
        this._ensure(style);
        if (style === 'cpt380' || style === 'fo380') this._arrive(RemotePointer.screenCode(this.key ? this.key() : '', x));

        const r = this._root.getBoundingClientRect();
        this._el.style.left = Math.round(x * (r.width || 1)) + 'px';
        this._el.style.top = Math.round(y * (r.height || 1)) + 'px';
        this._el.style.display = 'block';

        if (label && this._label.textContent !== label) this._label.textContent = label;

        // The A380's cursor has no click ring: only the arrival circle.
        if ((type === 'mousedown' || type === 'mouseup' || type === 'click') && !style.endsWith('380')) this._pulse();

        if (this._hideTimer) clearTimeout(this._hideTimer);
        this._hideTimer = setTimeout(() => { this._el.style.display = 'none'; }, this._hideDelayMs);
    }

    hide() {
        if (this._hideTimer) clearTimeout(this._hideTimer);
        if (this._el) this._el.style.display = 'none';
    }

    _ensure(wanted) {
        if (this._el) return;

        const el = document.createElement('div');
        el.style.cssText = 'position:absolute;left:0;top:0;width:0;height:0;' +
            'display:none;pointer-events:none;z-index:2147483647;';

        const style = wanted || 'arrow';
        this._style = style;
        const c = 'rgb(239,220,86)';
        if (style === 'cpt') {
            // iniBuilds' captain cursor, its centre on the point
            const d = 'M1 2L48 50L95 2M1 124L48 76L95 124M48 58V68M43 63H53';
            el.innerHTML = '<svg width="96" height="126" viewBox="0 0 96 126" style="position:absolute;left:-48px;top:-63px;">' +
                '<path fill="none" stroke="#000" stroke-width="2.5" d="' + d + '"/>' +
                '<path fill="none" stroke="' + c + '" stroke-width="2" d="' + d + '"/></svg>';
        } else if (style === 'fo') {
            // iniBuilds' F/O cursor: the circle is a bordered div (an SVG <circle> isn't drawn on these screens),
            // the cross a path like the captain's chevrons
            const d = 'M56 49V59M51 54H61';
            el.innerHTML = '<div style="position:absolute;left:-55px;top:-55px;width:106px;height:106px;border-radius:50%;' +
                'border:2px solid ' + c + ';box-shadow:0 0 0 1px #000, inset 0 0 0 1px #000;"></div>' +
                '<svg width="111" height="110" viewBox="0 0 111 110" style="position:absolute;left:-56px;top:-54px;">' +
                '<path fill="none" stroke="#000" stroke-width="2.5" d="' + d + '"/>' +
                '<path fill="none" stroke="' + c + '" stroke-width="2" d="' + d + '"/></svg>';
        } else if (style === 'cpt380' || style === 'fo380') {
            // iniBuilds' A380 cursor copied from the aircraft's own: two right-angled chevrons pointing at the
            // point from above and below (their tips 0.19 of an arm away), and a small cross on the point. The
            // size can be tuned live (L:FSC_CURSOR_SCALE).
            const k = RemotePointer.tune('L:FSC_CURSOR_SCALE', 1);
            this._k = k;
            const a = 70 * k, t = 0.19 * a, e = 0.707 * a, h = Math.max(3, 0.06 * a);
            const w = Math.ceil(2 * e + 8), hh = Math.ceil(2 * (t + e) + 8), cx = w / 2, cy = hh / 2;
            const f = (n) => n.toFixed(1);
            // F/O: the same turned a quarter (L:FSC_CURSOR_FO_TURN 0 keeps it upright).
            const turn = style === 'fo380' && RemotePointer.tune('L:FSC_CURSOR_FO_TURN', 1) ? 90 : 0;
            const d = 'M' + f(cx - e) + ' ' + f(cy - t - e) + 'L' + f(cx) + ' ' + f(cy - t) + 'L' + f(cx + e) + ' ' + f(cy - t - e) +
                'M' + f(cx - e) + ' ' + f(cy + t + e) + 'L' + f(cx) + ' ' + f(cy + t) + 'L' + f(cx + e) + ' ' + f(cy + t + e) +
                'M' + f(cx - h) + ' ' + f(cy) + 'H' + f(cx + h) + 'M' + f(cx) + ' ' + f(cy - h) + 'V' + f(cy + h);
            el.innerHTML = '<svg width="' + w + '" height="' + hh + '" viewBox="0 0 ' + w + ' ' + hh + '" style="position:absolute;left:' +
                f(-cx) + 'px;top:' + f(-cy) + 'px;transform:rotate(' + turn + 'deg);">' +
                '<path fill="none" stroke="#000" stroke-width="2.5" d="' + d + '"/>' +
                '<path fill="none" stroke="' + c + '" stroke-width="2" d="' + d + '"/></svg>';
        } else
        // cursor arrow: dark outline + bright fill so it stays visible on any display
        el.innerHTML =
            '<svg width="26" height="26" viewBox="0 0 24 24" style="position:absolute;left:-3px;top:-2px;">' +
            '<path d="M4 2 L4 19 L8.6 14.6 L11.6 21.5 L14.2 20.3 L11.2 13.6 L17.4 13.2 Z" ' +
            'fill="#ffd640" stroke="#101010" stroke-width="1.6" stroke-linejoin="round"/>' +
            '</svg>';

        const ring = document.createElement('div');
        ring.style.cssText = 'position:absolute;left:-14px;top:-14px;width:28px;height:28px;' +
            'border-radius:50%;border:2px solid #ffd640;opacity:0;transform:scale(0.3);';

        const label = document.createElement('div');
        label.style.cssText = 'position:absolute;left:16px;top:16px;padding:1px 5px;white-space:nowrap;' +
            'border-radius:3px;background:rgba(0,0,0,0.65);color:#ffd640;font:11px/1.4 sans-serif;';

        el.appendChild(ring);
        el.appendChild(label);

        this._ring = ring;
        this._label = label;
        this._el = el;
        this._root.appendChild(el);
    }

    // The A380's cursor plays its arrival only when it comes from another screen, not on every click. The screen
    // it last arrived on is kept in an L: variable: every display has its own page.
    _arrive(code) {
        if (!code || RemotePointer._get('L:FSC_CURSOR_ARRIVED') === code) return;
        try { SimVar.SetSimVarValue('L:FSC_CURSOR_ARRIVED', 'number', code); } catch (e) { }
        const el = this._el, svg = el && el.firstChild;
        if (!svg || !svg.style) return;
        // As in the aircraft: a circle shrinks onto the point, then the cursor appears at once. Sizes (in arms of
        // the cursor) and time can be tuned live.
        const a = 70 * RemotePointer.tune('L:FSC_CURSOR_SCALE', 1);
        const from = a * RemotePointer.tune('L:FSC_CURSOR_RING_FROM', 4);
        const to = a * RemotePointer.tune('L:FSC_CURSOR_RING_TO', 0.5);
        const ms = RemotePointer.tune('L:FSC_CURSOR_RING_MS', 700);
        if (this._ringArrive && this._ringArrive.parentNode) this._ringArrive.parentNode.removeChild(this._ringArrive);
        const ring = document.createElement('div');
        const size = (d) => 'left:' + (-d / 2) + 'px;top:' + (-d / 2) + 'px;width:' + d + 'px;height:' + d + 'px;';
        ring.style.cssText = 'position:absolute;' + size(from) + 'border-radius:50%;border:2px solid rgb(239,220,86);' +
            'box-sizing:border-box;pointer-events:none;';
        el.appendChild(ring);
        this._ringArrive = ring;
        svg.style.display = 'none';
        const start = Date.now();
        const step = () => {
            const q = Math.min(1, (Date.now() - start) / Math.max(1, ms));
            const d = from + (to - from) * q;
            ring.style.left = (-d / 2) + 'px'; ring.style.top = (-d / 2) + 'px';
            ring.style.width = d + 'px'; ring.style.height = d + 'px';
            if (q < 1) { setTimeout(step, 16); return; }
            if (ring.parentNode) ring.parentNode.removeChild(ring);
            svg.style.display = '';
        };
        setTimeout(step, 16);
    }

    // A live setting: an L: variable FS Copilot (or a test) can write, 0 or unset gives the default.
    static tune(name, dflt) {
        const v = (() => { try { return SimVar.GetSimVarValue(name, 'number'); } catch (e) { return 0; } })();
        if (name === 'L:FSC_CURSOR_FO_TURN') return v === 2 ? 0 : 1;   // 0 unset: turned, 2: upright
        return v > 0 ? v : dflt;
    }

    /** Short click feedback: an expanding ring around the pointer. */
    _pulse() {
        const ring = this._ring;
        ring.style.transition = 'none';
        ring.style.transform = 'scale(0.3)';
        ring.style.opacity = '0.95';

        setTimeout(() => {
            ring.style.transition = 'transform 260ms ease-out, opacity 260ms ease-out';
            ring.style.transform = 'scale(1.6)';
            ring.style.opacity = '0';
        }, 16);
    }
}

// Displays made with React and Redux keep the page they show in a store. Each value of the list goes to a variable
// of its own, which FS Copilot shares, what the other pilot has comes back in <name>_TO (one more than the value,
// 0 = nothing) and is put there with the store's own actions.
class StorePages {
    constructor(pages) {
        this._pages = pages;
        this._sent = {};
        this._shared = {};      // during a session: the last value of either pilot
        this._count = null;
        this._tries = 0;
        this._timer = setInterval(() => this._look(), 100);
    }

    stop() {
        clearInterval(this._timer);
        if (this._off) this._off();
        this._off = null;
        this._store = null;
    }

    static find() {
        const root = [].find.call(document.querySelectorAll('*'), (el) => Object.keys(el).some((k) => k.indexOf('__reactContainer$') === 0));
        if (!root) return null;
        const wait = [root[Object.keys(root).find((k) => k.indexOf('__reactContainer$') === 0)]];
        const isStore = (s) => s && typeof s.getState === 'function' && typeof s.dispatch === 'function' && typeof s.subscribe === 'function';
        for (let n = 0; wait.length && n < 20000; n++) {
            const f = wait.shift();
            if (!f) continue;
            const p = f.memoizedProps;
            if (p && isStore(p.store)) return p.store;
            if (p && p.value && isStore(p.value.store)) return p.value.store;
            wait.push(f.child, f.sibling);
        }
        return null;
    }

    // undefined: this display has no such value.
    _value(page) {
        let v = this._store.getState();
        const way = page.read.split('.');
        for (let i = 0; i < way.length; i++) {
            if (v === null || v === undefined) return undefined;
            v = v[way[i]];
        }
        return v === true ? 1 : v === false ? 0 : v;
    }

    _look() {
        if (!this._store) {
            // The displays may still be starting: often at first, then every 5 s.
            if (this._tries++ > 100 && this._tries % 50) return;
            this._store = StorePages.find();
            if (!this._store) return;
            this._off = this._store.subscribe(() => this._tell());
            console.log('[FsCopilot] [Pages] Store found, ' + this._pages.length + ' value(s) kept the same');
            this._tell();
        }
        const count = SimVar.GetSimVarValue('L:FSC_PAGE_COUNT', 'number');
        if (count === this._count) return;
        this._count = count;
        this._take();
    }

    _tell() {
        this._pages.forEach((page) => {
            const v = this._value(page);
            const n = typeof v === 'number' ? v : -1;
            const was = this._sent[page.name], shared = this._shared[page.name];
            if (was === n) return;
            this._sent[page.name] = n;
            const live = window.__fscSync === 'live';
            // Just there again (a tablet switched on starts with empty checklists): it takes what both had, or the
            // other pilot's would be emptied too.
            if (live && n >= 0 && was === -1 && shared >= 0 && shared !== n) {
                try { this._put(page, shared); } catch (e) { console.warn('[FsCopilot] [Pages] ' + page.read + ': ' + e); }
                if (this._sent[page.name] !== n) return;    // said by the change itself
            }
            if (live && n >= 0) this._shared[page.name] = n;
            SimVar.SetSimVarValue(page.name, 'number', n);
        });
    }

    // The pages open now, for a click to carry, map ranges and layers don't belong to it. '' until the store is
    // found.
    marks() {
        if (!this._store) return '';
        return this._pages.filter((p) => p.set).map((p) => { const v = this._value(p); return typeof v === 'number' ? v.toString(36) : '-'; }).join(',');
    }

    // Another number of pages: the other pilot's file isn't this one, so nothing can be said.
    same(marks) {
        const own = this.marks();
        return !own || own === marks || own.split(',').length !== marks.split(',').length;
    }

    open(marks) {
        const want = marks.split(',');
        this._pages.filter((p) => p.set).forEach((page, i) => {
            const to = parseInt(want[i], 36);
            if (!(to >= 0)) return;
            try { this._put(page, to); } catch (e) { console.warn('[FsCopilot] [Pages] ' + page.read + ': ' + e); }
        });
    }

    _take() {
        this._pages.forEach((page) => {
            const to = Math.round(SimVar.GetSimVarValue(page.name + '_TO', 'number')) - 1;
            if (!(to >= 0)) return;
            SimVar.SetSimVarValue(page.name + '_TO', 'number', 0);
            this._shared[page.name] = to;
            try { this._put(page, to); } catch (e) { console.warn('[FsCopilot] [Pages] ' + page.read + ': ' + e); }
        });
    }

    _put(page, to) {
        const now = this._value(page);
        if (now === undefined || now === to) return;
        const raw = page.read.split('.').reduce((v, k) => v[k], this._store.getState());
        const fill = (x) => {
            if (x === 'value') return typeof raw === 'boolean' ? to === 1 : to;
            if (Array.isArray(x)) return x.map(fill);
            if (x && typeof x === 'object') return Object.keys(x).reduce((o, k) => { o[k] = fill(x[k]); return o; }, {});
            return x;
        };
        const payload = fill(page.with);
        if (page.set || page.toggle) { this._store.dispatch({type: page.set || page.toggle, payload: payload}); return; }
        for (let n = 0; n < 50 && this._value(page) !== to; n++) {
            const before = this._value(page);
            this._store.dispatch({type: before < to ? page.up : page.down, payload: payload});
            if (this._value(page) === before) return;   // it goes no further
        }
    }
}

// The page a tablet made with React Router has open (/ground/fuel). Its history is found once, from the page's own parts.
class ReactRoute {
    static _history() {
        if (ReactRoute._found) return ReactRoute._found;
        if (Date.now() - (ReactRoute._at || 0) < 2000) return null;
        ReactRoute._at = Date.now();
        const root = [].find.call(document.querySelectorAll('*'), (el) => Object.keys(el).some((k) => k.indexOf('__reactContainer$') === 0));
        if (!root) return null;
        const wait = [root[Object.keys(root).find((k) => k.indexOf('__reactContainer$') === 0)]];
        for (let n = 0; wait.length && n < 20000; n++) {
            const f = wait.shift();
            if (!f) continue;
            const p = f.memoizedProps, h = p && (p.history || (p.value && p.value.history));
            if (h && h.location && typeof h.location.pathname === 'string' && typeof h.push === 'function') return ReactRoute._found = h;
            wait.push(f.child, f.sibling);
        }
        return null;
    }

    static get() { const h = ReactRoute._history(); return h ? h.location.pathname : ''; }

    // while: what the page only has with the tablet switched on.
    static on() { return !ReactRoute.shown || !!document.querySelector(ReactRoute.shown); }

    static open(path) { const h = ReactRoute._history(); if (h && h.location.pathname !== path) h.push(path); }
}

// A display that takes the real keyboard itself and passes the typed line on to the other displays with an event.
// After each key it took, the whole line goes to the other pilot: keys on their own would get lost when they
// arrive close together.
class TypedKeys {
    constructor(setup, send, press) {
        this._bus = RegisterViewListener('JS_LISTENER_SIMVARS', null, true);
        this._event = setup.text;
        this._on = (s) => { if (s && Object.prototype.hasOwnProperty.call(s, 'text')) this._line = s.text; };
        this._bus.on(setup.text, this._on);
        const tell = () => {
            this._timer = null;
            if (this._line !== undefined && this._line !== this._told) send(JSON.stringify(this._told = this._line));
        };
        // The display stops the event when it has used the key. It hasn't seen it yet when this runs.
        const after = (ev, fn) => { if (!ev.selfEmit) setTimeout(() => { if (ev.defaultPrevented) fn(); }, 0); };
        this._down = (ev) => {
            if ((ev.which || ev.keyCode) !== 13) after(ev, () => { this._told = undefined; if (!this._timer) this._timer = setTimeout(tell, 40); });
        };
        this._press = (ev) => {
            if ((ev.which || ev.charCode) === 13) after(ev, () => { if (this._timer) { clearTimeout(this._timer); tell(); } setTimeout(() => press(setup.enter), 150); });
        };
        window.addEventListener('keydown', this._down, true);
        window.addEventListener('keypress', this._press, true);
    }

    take(value) {
        let line;
        try { line = JSON.parse(value); } catch (e) { return; }
        if ((typeof line !== 'string' && line !== null) || line === this._line) return;
        this._told = line;
        this._bus.triggerToAllSubscribers(this._event, {text: line, data: null});
    }

    stop() {
        if (this._timer) clearTimeout(this._timer);
        this._bus.off(this._event, this._on);
        window.removeEventListener('keydown', this._down, true);
        window.removeEventListener('keypress', this._press, true);
    }
}

// An aircraft with one typed line for the whole cockpit, where each pilot still types a line of their own: the
// keys aren't shared, and what stands in the line goes along with the click (or ENTER) that puts it into a field.
// For that click only, this page shows the other pilot's line, then its own again. The page empties the line once
// it has taken it, maybe seconds later: for the other pilot's click that must not empty this pilot's.
class OwnLine {
    constructor(setup, pointer) {
        this._event = setup.text;
        this._pointer = pointer;
        this._mine = {text: '', data: null};
        this._theirs = null;
        this._entries = [];
        this._offs = [];

        const bus = RegisterViewListener('JS_LISTENER_SIMVARS', null, true);
        const has = (s, k) => !!s && Object.prototype.hasOwnProperty.call(s, k);
        const on = (s) => {
            if (this._local || !has(s, 'text')) return;
            this._mine = {text: s.text, data: s.data === undefined ? null : s.data};
            if (this._theirs) this._put(this._theirs);
        };
        bus.on(this._event, on);
        this._offs.push(() => bus.off(this._event, on));

        const type = Object.getPrototypeOf(bus);
        const send = type.triggerToAllSubscribers;
        const self = this;
        type.triggerToAllSubscribers = function (event, arg) {
            if (event === self._event && arg) {
                if (self._clicking && (has(arg, 'text') || arg.error)) return;
                if ((arg.error || (arg.text === '' && !arg.data)) && self._isTheirs(!!arg.error)) return;
            }
            return send.apply(this, arguments);
        };
        this._offs.push(() => { type.triggerToAllSubscribers = send; });

        // A field listens for ENTER only while the mouse is on it.
        const names = setup.enters.filter((n) => n.indexOf('H:') === 0).map((n) => n.slice(2));
        const waiting = [];
        const enter = () => { if (waiting.length && this._mouse) this._pointer.pressAt(this._mouse); };
        names.forEach((n) => document.addEventListener(n, enter, true));
        const add = document.addEventListener, remove = document.removeEventListener;
        document.addEventListener = function (t, fn) {
            if (t === names[0] && waiting.indexOf(fn) < 0) waiting.push(fn);
            return add.apply(document, arguments);
        };
        document.removeEventListener = function (t, fn) {
            const at = t === names[0] ? waiting.indexOf(fn) : -1;
            if (at >= 0) waiting.splice(at, 1);
            return remove.apply(document, arguments);
        };
        this._offs.push(() => {
            document.addEventListener = add;
            document.removeEventListener = remove;
            names.forEach((n) => document.removeEventListener(n, enter, true));
        });
        setup.enters.filter((n) => n.indexOf('H:') !== 0).forEach((n) => {
            bus.on(n, enter);
            this._offs.push(() => bus.off(n, enter));
        });
        const move = (ev) => { if (!pointer._isOurs(ev)) this._mouse = {clientX: ev.clientX, clientY: ev.clientY, target: ev.target}; };
        document.addEventListener('mousemove', move, true);
        this._offs.push(() => document.removeEventListener('mousemove', move, true));
        // This pilot's own click while the other one's line stands here waits until the own line is back.
        const click = (ev) => {
            if (!this._theirs || pointer._isOurs(ev)) return;
            ev.stopImmediatePropagation();
            ev.preventDefault();
            const x = ev.clientX, y = ev.clientY, button = ev.button, target = ev.target;
            const again = () => {
                if (!this._pointer) return;
                if (this._theirs) { setTimeout(again, Pointer.LINE_MS); return; }
                this._own();
                this._pointer._fire(this._pointer._overlay.hitTest(x, y) || target, 'click', x, y, 0, button);
            };
            setTimeout(again, Pointer.LINE_MS * 2);
        };
        window.addEventListener('click', click, true);
        this._offs.push(() => window.removeEventListener('click', click, true));
        pointer.useLine(this);
        pointer.onCapture((m) => { if (this._pointer && m.k === 'press' && !this._theirs) this._own(); });
    }

    now() { return this._mine; }

    // The line that came with a click, or null.
    of(msg) {
        try {
            const l = JSON.parse(msg.x).l;
            return Array.isArray(l) && (typeof l[0] === 'string' || l[0] === null) ? {text: l[0], data: l[1] === undefined ? null : l[1]} : null;
        } catch (e) { return null; }
    }

    show(line, x, y) {
        this._theirs = line;
        this._put(line);
        if (line.text !== '') this._entries.push({at: Date.now(), theirs: true, x: x, y: y});
    }

    clicking(on) { this._clicking = on; }

    putBack() {
        this._theirs = null;
        this._put(this._mine);
    }

    // In this page only, at once: the other displays keep showing this pilot's line.
    _put(line) {
        this._local = true;
        try { Coherent.trigger(this._event, {text: line.text, data: line.data}); } finally { this._local = false; }
    }

    _own() { if (this._mine.text !== '') this._entries.push({at: Date.now(), theirs: false}); }

    // Whose entry a field has just finished with. The newest first: an older one still open either takes the
    // aircraft longer or was no click on a field, and with two at once each pilot's line is emptied once anyway.
    _isTheirs(refused) {
        const now = Date.now();
        this._entries = this._entries.filter((e) => now - e.at < OwnLine.ENTRY_MS);
        const e = this._entries.pop();
        if (e && e.theirs && refused) this._passOver(e.x, e.y);
        return !!e && e.theirs;
    }

    // A field that refused a line stays open for a new one until the mouse leaves it. The other pilot's mouse
    // isn't here, so the field would go on showing this pilot's line.
    _passOver(x, y) {
        const p = this._pointer, m = this._mouse;
        if (!p || (m && Math.abs(m.clientX - x) < 200 && Math.abs(m.clientY - y) < 30)) return;
        const pass = (type) => {
            const el = this._pointer && p._overlay.hitTest(x, y);
            if (!el) return;
            const ev = new MouseEvent(type, {bubbles: true, cancelable: true, view: window, clientX: x, clientY: y});
            ev.selfEmit = true;
            el.dispatchEvent(ev);
        };
        setTimeout(() => pass('mouseover'), 50);
        setTimeout(() => pass('mouseout'), 200);
    }

    stop() {
        this._offs.forEach((off) => off());
        if (this._pointer) this._pointer.useLine(null);
        this._pointer = null;
    }
}
OwnLine.ENTRY_MS = 300000;

// A value a tablet keeps in its own script instead of in a box: Settings.simbrief_id. Only a path of names, never
// code.
class PageValue {
    constructor(path, event) { this.path = path; this.event = event; }

    static is(name) { return PageValue.PATH.test(name); }

    _at() {
        const names = this.path.split('.');
        const last = names.pop();
        let on;
        try { on = (0, eval)(names.shift()); } catch (e) { return null; }     // a class of the page is no property of window
        while (on && names.length) on = on[names.shift()];
        return on && Object.prototype.hasOwnProperty.call(on, last) && typeof on[last] === 'string' ? {on, last} : null;
    }

    get here() { return !!this._at(); }

    get value() {
        const at = this._at();
        const v = at ? at.on[at.last] : '';
        return PageValue.EMPTY.indexOf(v) >= 0 ? '' : v;
    }

    // Whatever is there, also a word for nothing: what has to come back.
    get raw() { const at = this._at(); return at ? at.on[at.last] : ''; }

    put(value) {
        const at = this._at();
        if (!at || at.on[at.last] === value) return;
        at.on[at.last] = value;
        if (!this.event) return;
        // The page shows it again when it's told so on its own bus.
        const all = document.getElementsByTagName('*');
        for (let i = 0; i < all.length; i++) {
            const bus = all[i].eventBus || all[i].bus;
            if (bus && typeof bus.getPublisher === 'function') { bus.getPublisher().pub(this.event, true); return; }
        }
    }
}
PageValue.PATH = /^[A-Za-z_$][\w$]*(\.[A-Za-z_$][\w$]*)+$/;
PageValue.EMPTY = ['NONE', 'NULL', 'none', 'null', 'undefined'];

// Variables a page orders something with (L:B747_SETUP_GO). The aircraft clears them in the same frame, so nobody outside
// sees them: taken where the page writes them.
class TabletOrders {
    static watch(names, tell) {
        TabletOrders._names = names;
        TabletOrders._tell = tell;
        if (TabletOrders._on || !names.length || typeof SimVar === 'undefined' || !SimVar.SetSimVarValue) return;
        TabletOrders._on = true;
        const set = SimVar.SetSimVarValue;
        SimVar.SetSimVarValue = function (name, unit, value) {
            const done = set.apply(this, arguments);
            try { if (TabletOrders._names.indexOf(name) >= 0 && Number(value)) TabletOrders._tell(name, Number(value)); } catch (e) { /* the aircraft's own call goes first */ }
            return done;
        };
    }
}

// An option a tablet keeps in the simulator's own storage (GetStoredData). Never set there: the default from the Extras
// file counts. The aircraft's displays hear of a change on the event they use among themselves.
class StoredValue {
    constructor(field, setup) { this._key = field.slice(7); this._setup = setup || {}; }

    get raw() { try { return String(GetStoredData(this._key) || ''); } catch (e) { return ''; } }

    get value() { return this.raw || this._setup.none || ''; }

    // say: tell the aircraft either way. At the end another screen may have put the value back already, without the event.
    put(value, say) {
        if (this.raw === value && !say) return;
        try { SetStoredData(this._key, value); } catch (e) { return; }
        const event = this._setup.event, before = this._setup.prefix || '';
        if (!event) return;
        StoredValue._bus = StoredValue._bus || RegisterViewListener('JS_LISTENER_SIMVARS', null, true);
        StoredValue._bus.triggerToAllSubscribers(event, this._key.indexOf(before) === 0 ? this._key.slice(before.length) : this._key, value || this._setup.none || '');
    }
}

// Text fields that hold the pilot in control's text on both PCs during a session (the SimBrief ID). The own text
// is kept in the simulator's own storage before the other one goes in, and put back when the session ends, or the
// next time the aircraft loads if the simulator closed first. The text is never logged.
class SessionFields {
    constructor(send) {
        this._send = send;
        this._fields = [];
        this._own = SessionFields._kept();     // left from a session the simulator closed in
        this._told = {};
        this._box = {};                        // FS Copilot's own box: it goes before what either tablet has
        this._liveAt = 0;
        this._started = Date.now();
        this._timer = setInterval(() => this._look(), 1000);
    }

    configure(fields, events, setups) { this._fields = fields; this._events = events || {}; this._setups = setups || {}; }

    // The box, or the place in the page's script, null while the page has none.
    _box_(name) {
        if (name.indexOf('stored:') === 0) return new StoredValue(name, (this._setups || {})[name]);
        if (PageValue.is(name)) { const v = new PageValue(name, (this._events || {})[name]); return v.here ? v : null; }
        if (name.indexOf('label:') === 0) return SessionFields._labelled(name.slice(6));
        return Pointer.textField(document.getElementById(name));
    }

    // A box without an id: the one beside the label with these words.
    static _labelled(words) {
        const labels = document.getElementsByTagName('label');
        for (let i = 0; i < labels.length; i++) {
            if (labels[i].textContent.trim() !== words) continue;
            const el = Pointer.textField(labels[i].control) || (labels[i].parentElement && Pointer.textField(labels[i].parentElement.querySelector('input,textarea')));
            if (el) return el;
        }
        return null;
    }


    static _kept() { try { return JSON.parse(GetStoredData(SessionFields.KEY) || '{}') || {}; } catch (e) { return {}; } }

    static _keep(all) { try { SetStoredData(SessionFields.KEY, JSON.stringify(all)); } catch (e) { /* no storage here */ } }

    static _put(el, value) {
        if (el instanceof PageValue || el instanceof StoredValue) { el.put(value); return; }
        if (el.value === value) return;
        const d = Object.getOwnPropertyDescriptor(el.tagName === 'TEXTAREA' ? HTMLTextAreaElement.prototype : HTMLInputElement.prototype, 'value');
        if (d && d.set) d.set.call(el, value); else el.value = value;
        el.dispatchEvent(new Event('input', {bubbles: true}));
        el.dispatchEvent(new Event('change', {bubbles: true}));
    }

    state(sync, role) {
        const was = this._sync;
        this._sync = sync;
        this._role = role;
        this._stateAt = Date.now();
        if (sync === 'live' && was !== 'live') this._liveAt = Date.now();
        if (sync === 'none') { this._told = {}; if (was && was !== 'none') this.restore(); }
    }

    take(name, value, box) {
        if (this._sync !== 'live' || typeof value !== 'string' || this._fields.indexOf(name) < 0) return;
        if (box) {
            if (!value) { if (this._box[name]) { delete this._box[name]; this._back(name); } return; }
            this._box[name] = value;
        } else if (this._role === 'master' || this._box[name] || !value) return;
        const el = this._box_(name);
        if (!el || (box && el === document.activeElement)) return;   // said again every few seconds
        if (!Object.prototype.hasOwnProperty.call(this._own, name)) {
            if (el instanceof PageValue) this._own[name] = el.raw;   // the page saves nothing, so nothing to keep for later
            else {
                const kept = SessionFields._kept();
                if (!Object.prototype.hasOwnProperty.call(kept, name)) { kept[name] = el instanceof StoredValue ? el.raw : el.value; SessionFields._keep(kept); }
                this._own[name] = kept[name];
            }
        }
        SessionFields._put(el, value);
    }

    // The box was emptied during the session: the own text again, for now.
    _back(name) {
        const kept = SessionFields._kept();
        const all = Object.assign({}, kept, this._own);
        const el = this._box_(name);
        if (!el || !Object.prototype.hasOwnProperty.call(all, name)) return;
        SessionFields._put(el, all[name]);
        delete this._own[name];
        delete kept[name];
        SessionFields._keep(kept);
    }

    restore() {
        this._box = {};
        const kept = SessionFields._kept();
        const all = Object.assign({}, kept, this._own);
        let left = false;
        Object.keys(all).forEach((name) => {
            const el = this._box_(name);
            if (!el) { left = !PageValue.is(name) || left; return; }
            if (el instanceof StoredValue) el.put(all[name], true); else SessionFields._put(el, all[name]);
            delete kept[name];
        });
        this._own = {};
        if (!left || Object.keys(kept).length) SessionFields._keep(kept);
    }

    _look() {
        const now = Date.now();
        // The app is gone, or was never there: nothing holds the other pilot's text any more.
        const gone = now - Math.max(this._stateAt || 0, this._started) > SessionFields.GONE_MS;
        if (gone || (this._sync === 'none' && now - this._started > SessionFields.GONE_MS)) {
            this._sync = 'none';
            if (!this._checked && (Object.keys(this._own).length || Object.keys(SessionFields._kept()).length)) this.restore();
            this._checked = true;
            return;
        }
        this._checked = false;
        if (this._sync !== 'live' || this._role !== 'master' || now - this._liveAt < 3000) return;
        this._fields.forEach((name) => {
            const el = this._box_(name);
            if (!el || !el.value || el === document.activeElement) return;
            const told = this._told[name];
            const value = el.value;
            if (told && told.value === value && now - told.at < 10000) return;
            this._told[name] = {value: value, at: now};
            this._send(name, value);
        });
    }
}
SessionFields.KEY = 'FSC_OWN_FIELDS';
SessionFields.GONE_MS = 30000;

class Hook {
    constructor(instrument) {
        const hookId = Math.floor(Math.random() * 100000);
        const id = instrument.instrumentIdentifier;
        // document.title = 'FS Copilot Hook - ' + id;
        SimVar.SetSimVarValue('L:FSC_HOOK', 'number', hookId);

        const bus = new Bus();

        // FS Copilot: per page identity. The aircraft uses the very same instrument identifier
        // ("WasmInstrument") for every display panel, so the panel name has to be part of the
        // address, otherwise DU2/DU4/DU6/DU7/DU8 cannot be told apart nor targeted individually.
        const panel = (typeof globalPanelData !== 'undefined' && globalPanelData && globalPanelData.sName)
            ? String(globalPanelData.sName)
            : String(document.title || '').split(' - ')[0];

        // Wasm displays carry their gauge name in the instrument url, e.g.
        // html_ui/Pages/VCockpit/Instruments/WasmInstrument/WasmInstrument.html
        //     ?wasm_module=SimObjects\Airplanes\inibuilds-a380\common\panel\inibuilds-A380.wasm&wasm_gauge=RUD
        const url = String(instrument.getAttribute('Url') || '');
        const gauge = String((url.match(/wasm_gauge=([^&]+)/i) || [])[1] || '');
        const module = String((url.match(/wasm_module=([^&]+)/i) || [])[1] || '').split(/[\\/]/).pop();
        // The A380's displays are called just DU, a name another aircraft could use too.
        const family = gauge === 'DU' && /^inibuilds-a380\.wasm$/i.test(module) ? 'DU_A380' : gauge;
        const guid = String(instrument.getAttribute('Guid') || '');

        // Creation time: panel names (VCockpit53) are not stable across reloads or add-ons, so the
        // host app derives the display order from this timestamp instead (same clock for every page).
        const created = Date.now();

        // e.g. "VCockpit92:WasmInstrument:RUD"
        let screen = [panel, id, gauge].filter(p => !!p).join(':');
        // Three CDUs on one page (PMDG 777) would all be called the same: the second becomes ...:CDUScreen~2.
        if (gauge && !Channel.NUMBERED[family]) {
            const met = window.fscScreenNames || (window.fscScreenNames = {});
            const seen = met[screen] || (met[screen] = []);
            if (seen.indexOf(guid) < 0) seen.push(guid);
            const place = seen.indexOf(guid) + 1;
            if (place > 1) screen += '~' + place;
        }

        // Accepts an exact screen address, a bare instrument identifier, the gauge name, or "*".
        const matches = (target) => !target || target === '*' || target === screen || target === id ||
            (!!gauge && target === gauge);

        // Screens whose pointer is shared session wide (pushed by the host app once the aircraft
        // profile is loaded): {"type":"screens","list":["VCockpit53", ...],"clicks":false}.
        const config = window.fscScreens || (window.fscScreens = {keys: [], clicks: false});

        const isShared = () => {
            if (this._wasm) return true;    // listed in the Extras file: comes with the config message
            if (!config.keys || !config.keys.length) return false;

            const address = screen.toLowerCase();
            for (let i = 0; i < config.keys.length; i++) {
                const key = String(config.keys[i] || '').toLowerCase();
                if (key && address.indexOf(key) >= 0) return true;
            }
            return false;
        };

        // The comm bus payload is carried through a fixed 512 byte WASM buffer (str_msg),
        // anything longer is dropped on the way to the host app.
        const send = (msg) => {
            if (JSON.stringify(msg).length < 500) {
                bus.send(msg);
                return;
            }

            msg.detail = String(msg.detail || '').slice(0, 120);
            msg.title = String(msg.title || '').slice(0, 24);
            if (JSON.stringify(msg).length < 500) {
                bus.send(msg);
                return;
            }

            msg.detail = String(msg.detail).slice(0, 64);
            msg.title = String(msg.title).slice(0, 12);
            bus.send(msg);
        };

        // One channel per document, shared by every hook in it.
        if (!window.fscChannel) window.fscChannel = new Channel();
        const channel = window.fscChannel;
        this.key = Channel.keyFor(instrument);
        if (/^iniEfbA350(V2_|\|)/.test(this.key)) Hook.catchEfb();
        // A380 tablets and OIS, A340 tablets: typing and pages only, their failures aren't shared yet.
        if (/^iniEfbA380(Ext|Int)_|^iniEfbA340/i.test(this.key)) Hook.catchEfb(true);
        this._announce(instrument, channel);
        const plainKey = this.key;

        this._pointerMode = false;
        this._pointer = null;       // made here, not by another display of this page

        // A display drawn by the aircraft's own program (WASM) that the Extras file lists: the app says what it's
        // called (DU#2), since they all have the same name here.
        this._wasm = null;
        const takeWasm = (list) => {
            if (!gauge || Channel.NUMBERED[family]) return;
            const now = (list && list[screen]) || null;
            if (JSON.stringify(now) === JSON.stringify(this._wasm)) return;
            if (this._pointerMode) this._configure([], instrument, channel);
            this._wasm = now;
            this.key = now ? now.key : plainKey;
            events.capturePointer = isShared();
            console.log('[FsCopilot] [Hook] ' + screen + ' is ' + this.key);
            this._announce(instrument, channel);
        };
        channel.addEventListener('message', (msg) => {
            if (!msg) return;
            if (msg.t === 'config') {
                if (msg.seat === 'cpt' || msg.seat === 'fo') window.__fscSeat = msg.seat;
                window.__fscLoopback = msg.loopback === true;
                takeWasm(msg.wasm);
                this._configure((msg.pointer || []).concat(this._wasm && this._wasm.clicks !== false ? [this.key] : []), instrument, channel);
                this._keepPages(msg.pages || []);
                this._extras(msg, channel);
                if (msg.seat && /^iniEfbA350V2_/.test(this.key)) this._setSeat(instrument, channel, msg.seat);
                if (/^iniEfbA350V2_/.test(this.key)) this._syncFailures(instrument, channel);
            } else if (msg.t === 'state') {
                if (msg.sync === 'none' && this._sync === 'live') RemotePointer.forget();
                this._sync = msg.sync;
                this._role = msg.role;
                window.__fscSync = msg.sync;
                window.__fscRole = msg.role;
                if (this._fields) this._fields.state(msg.sync, msg.role);
                this._mine = msg.mine !== false;
                if (this._same) this._same.state(msg.sync, this._mine);
                if (this._pointer) this._pointer.updateState(msg.sync, msg.role);
            } else if (msg.t === 'failure') {
                if (this._onPeerFailure) this._onPeerFailure(msg);
            } else if (msg.t === 'field') {
                if (msg.field === 'keyboard') { if (this._typed) this._typed.take(msg.value); }
                else if (this._fields) this._fields.take(msg.field, msg.value, msg.box === true);
            } else if (msg.t === 'displays') {
                if (this._same && msg.key === this.key && msg.data) { msg.data.mine = msg.mine === true; this._same.take(msg.data); }
            } else if (msg.t === 'efbpage') {
                if (this._onPeerPage && msg.key === this.key) this._onPeerPage(msg.page, !!msg.beat);
            } else if (msg.t === 'pointer') {
                // For another display of this page: that one answers.
                const mine = this._pointer;
                if (!mine || !msg.msg) return;
                if (msg.msg.key && msg.msg.key !== mine.key &&
                    (mine !== window.fscPointer || window.fscPointers.some((p) => p.key === msg.msg.key))) return;
                if (!mine.replay(msg.msg) && msg.msg.id) {
                    channel.send({t: 'done', id: msg.msg.id, r: 'missed', page: '', waited: 0});
                }
            }
        });
        channel.addEventListener('close', (info) => {
            if (this._pointer) {
                this._pointer.linkClosed(!!info && info.deliberate === true);
            }
        });

        if (!window.fscStatsTimer) {
            window.fscStatsTimer = setInterval(() => {
                const report = {t: 'stats', link: channel.stats()};
                if (window.fscPointer) {
                    report.key = window.fscPointer.key;
                    report.pointer = window.fscPointer.stats();
                }
                channel.send(report);
                (window.fscPointers || []).forEach((p) => {
                    const s = p.stats();
                    // Up to 25 displays on a 777: only those that were used.
                    if (p !== window.fscPointer && s.captured + s.replayed + s.missed + s.stalled) channel.send({t: 'stats', key: p.key, pointer: s});
                });
            }, 60000);
        }

        this._press = (name) => bus.send({type: 'hevent', name: name});
        // A tablet that still has the other pilot's text from a session the simulator closed in.
        if (Object.keys(SessionFields._kept()).length) this._fields = new SessionFields((f, v) => channel.send({t: 'field', field: f, value: v}));

        setTimeout(() => { if (!this._same) SameDisplays.leftOver(this.key.split('|')[0]); }, 45000);

        const interact = instrument.onInteractionEvent;
        instrument.onInteractionEvent = (_args) => {
            interact.call(instrument, _args);
            if (SimVar.GetSimVarValue('L:FSC_HOOK', 'number') != hookId) return;
            bus.send({type: 'hevent', name: _args[0]});
        }

        /* FS Copilot: pointer (mousemove/mousedown/mouseup) bridge for DU style screens.
           Unlike the original implementation this runs for non-interactive instruments too,
           because displays like e.g. WasmInstrument panels never set isInteractive. */
        const events = this._events = new HtmlEvents(instrument, screen);
        events.capturePointer = isShared();

        const pointer = new RemotePointer(instrument);
        pointer.key = () => this.key;
        this._glass = !!gauge;
        if (this._glass && /^DU_A3[58]0/.test(family)) {
            if (family === 'DU_A380') RemotePointer.parkOther();
            else RemotePointer.hideOther(instrument, () => this.key, (ev) => events._onMouseMove(ev));
            RemotePointer.watchOwn(instrument, () => this.key);
        }
        this._remote = pointer;
        this._logNo = 0;

        // Click queue test: once the app's list is complete this display gets its own key.
        const numberKey = (list) => {
            const key = Channel.numberedKey(family, screen, list);
            if (!key || key === this.key) return;
            if (this._pointerMode) this._configure([], instrument, channel);
            this.key = key;
            console.log('[FsCopilot] [Hook] ' + screen + ' is ' + key);
            this._announce(instrument, channel);
        };

        events.addEventListener('emit', ev => {
            // On a queued display only the moving arrow still uses the old path (captured on shared displays
            // only).
            if ((this._pointerMode || this._wasm) && ev.type !== 'mousemove') return;
            bus.send({
                type: 'interact',
                instrument: screen,
                event: ev.type,
                id: ev.id,
                value: ev.value,
                x: ev.x,
                y: ev.y
            });
        });

        // Discovery mode: report what this instrument/page looks like, so the host app can
        // address the right screen (DU2, DU4, ...) and know its size/origin.
        const info = () => {
            const d = events.describe();
            const r = d.rect;

            // Fields the simulator exposes for this panel: helps to find a stable display id.
            const keys = (typeof globalPanelData !== 'undefined' && globalPanelData)
                ? Object.keys(globalPanelData).join(',')
                : '';

            const cfg = (typeof globalPanelData !== 'undefined' && globalPanelData && globalPanelData.sConfigFile)
                ? String(globalPanelData.sConfigFile).split('\\').pop()
                : '';

            send({
                type: 'screen',
                action: 'info',
                instrument: screen,
                title: String(document.title || ''),
                gauge: gauge,
                wasm: module,
                guid: guid,
                t: created,
                w: r[2],
                h: r[3],
                elements: d.elements,
                interactive: !!instrument.isInteractive,
                detail: ('page=' + d.page[0] + 'x' + d.page[1] + (cfg ? ' cfg=' + cfg : '')).slice(0, 120),
                keys: keys.slice(0, 96)
            });
        };

        // the panel is not laid out right after the instrument has been created
        setTimeout(info, 3000);

        // While a flight loads every size is 0: say it again once known, so that the app can leave out programs
        // without a picture, which are "displays" of 1x1.
        if (gauge && !Channel.NUMBERED[family]) setTimeout(() => {
            const wide = () => { try { return instrument.getBoundingClientRect().width > 0; } catch (e) { return false; } };
            if (wide()) return;
            let tries = 0;
            const timer = setInterval(() => {
                if (wide()) info();
                if (wide() || ++tries >= 300) clearInterval(timer);
            }, 1000);
        }, 3000);

        // Hovering a display in the cockpit tells the host app which screen the pilot is pointing at
        // (the simulator dispatches mouseenter on the instrument, see OnMouseEnter in VCockpit.js):
        // that is how a display can be labelled without trusting the panel number.
        instrument.addEventListener('mouseenter', () => send({
            type: 'screen',
            action: 'focus',
            instrument: screen,
            title: String(document.title || ''),
            t: created
        }));

        bus.addEventListener('message', msg => {
            if (msg.type === 'screens') {
                config.keys = Array.isArray(msg.list) ? msg.list : [];
                config.clicks = msg.clicks === true;
                events.capturePointer = isShared();
                numberKey(config.keys);
                return;
            }

            if (msg.type === 'interact') {
                // An instrument opted in to pointer sync is off the element-name path both ways.
                if (this._pointerMode || this._wasm) {
                    // Draw the arrow only: a stray move must not reach a display mid-press.
                    if (msg.event === 'mousemove' && (this._glass || isShared()) && matches(msg.instrument)) {
                        if (this._pointer && this._pointer.follow(msg.x, msg.y)) pointer.hide();
                        else pointer.update(msg.from || 'Co-pilot', msg.x, msg.y, msg.event);
                    }
                    return;
                }
                if (!matches(msg.instrument)) return;

                // Glass displays (a Wasm gauge) never accept a replayed click: the simulator
                // generates mouseup/click itself from the shared press. Guarded here as well so an
                // older peer build cannot inject them either.
                const glass = !!gauge;
                if (glass && !config.clicks && (msg.event === 'mouseup' || msg.event === 'click')) {
                    console.log(`[FsCopilot] [Hook] ${msg.event} ignored for glass display ${screen}`);
                    return;
                }

                const byPoint = typeof msg.x === 'number' && typeof msg.y === 'number' &&
                    (msg.event === 'mousemove' || msg.event === 'mousedown' || msg.event === 'mouseup' || msg.event === 'click');

                if (byPoint) {
                    pointer.update(msg.from || 'Co-pilot', msg.x, msg.y, msg.event);
                    events.dispatchAt(msg.event, msg.x, msg.y);
                }
                else events.dispatch(msg.event, msg.id, msg.value);
                return;
            }

            if (msg.type !== 'screen') return;
            if (!matches(msg.instrument)) return;

            switch (msg.action) {
                case 'info':
                    info();
                    break;

                case 'probe': {
                    const hit = events.hitTest(msg.x, msg.y);
                    send({
                        type: 'screen',
                        action: 'hit',
                        instrument: screen,
                        x: hit.x,
                        y: hit.y,
                        detail: hit.tag +
                            (hit.cls ? '.' + String(hit.cls).slice(0, 40) : '') +
                            ' px=' + hit.px + ',' + hit.py +
                            ' rect=' + hit.rect.join(',') +
                            (hit.text ? ' text="' + hit.text + '"' : '')
                    });
                    break;
                }

                case 'move':
                case 'click': {
                    const el = events.dispatchAt(msg.action === 'click' ? 'mouseup' : 'mousemove', msg.x, msg.y);
                    const hit = events.hitTest(msg.x, msg.y);
                    send({
                        type: 'screen',
                        action: msg.action === 'click' ? 'clicked' : 'moved',
                        instrument: screen,
                        x: hit.x,
                        y: hit.y,
                        detail: el.tagName + ' px=' + hit.px + ',' + hit.py + ' rect=' + hit.rect.join(',')
                    });
                    break;
                }
            }
        });
    }

    /* An instrument not laid out yet measures as zero, so retry until it answers. */
    _announce(instrument, channel) {
        const measure = () => {
            try {
                const r = instrument.getBoundingClientRect();
                if (r && r.width > 0) return [Math.round(r.width), Math.round(r.height)];
            } catch (e) { /* not laid out */ }
            return null;
        };

        const rect = measure();
        // order: this page reports when each replayed gesture has ended.
        channel.hello(this.key, rect ? {rect: rect, order: 1} : {order: 1});
        if (rect) return;

        let tries = 0;
        const timer = setInterval(() => {
            const late = measure();
            if (late) {
                channel.hello(this.key, {rect: late, order: 1});
                console.log('[FsCopilot] [Hook] ' + this.key + ' measured late: ' +
                    late[0] + 'x' + late[1] + ' after ' + (tries + 1) + 's');
            }
            if (late || ++tries >= 60) clearInterval(timer);
        }, 1000);
    }

    // Stats messages are written to the app's log as they are, which makes it the click record: the 'sent' lines
    // of one pilot must match the 'replayed' lines of the other.
    _logClick(channel, what, m) {
        const p = m.k === 'drag' ? m.path[0] : null;
        const e = m.k === 'drag' ? m.path[m.path.length - 1] : null;
        channel.send({t: 'stats', click: what, n: ++this._logNo, key: m.key, k: m.k,
            at: p ? [p[1], p[2]] : [m.nx, m.ny], to: e ? [e[1], e[2]] : [m.ux, m.uy],
            id: m.id, hold: m.hold, x: m.x || '', time: new Date().toISOString()});
    }

    // Tablet: tells A350Keys whether a text field has the focus, so typed keys are shared only while the pilot
    // types into the tablet, and logs it, so both pilots' logs can be compared.
    _watchFields(channel) {
        let on = null;
        const check = () => {
            const el = Pointer.textField(document.activeElement);
            const now = !!el;
            if (now === on) return;
            on = now;
            if (this._keyLink) this._keyLink.field(now);
            channel.send({t: 'stats', efbField: now ? 'focused' : 'none', key: this.key,
                tag: el ? el.tagName + ':' + (el.type || '') : '', time: new Date().toISOString()});
        };
        // focusout fires before the next element has the focus: look once things have settled.
        const later = () => setTimeout(check, 0);
        document.addEventListener('focusin', later, true);
        document.addEventListener('focusout', later, true);
        const timer = setInterval(check, 500);   // a field closed by the page itself sends no event
        this._unwatch = () => {
            document.removeEventListener('focusin', later, true);
            document.removeEventListener('focusout', later, true);
            clearInterval(timer);
        };
    }

    // Tablet pages: each tablet tells the other PC which page it shows. When the other pilot's tablet went to
    // another page and this one didn't follow (a lost click), this one goes there too, once clicks have settled,
    // so a click still on its way never lands on a different page.
    _followPages(instrument, channel) {
        const QUIET = 1500, OWN = 3000, BEAT = 10000;
        const log = (what, extra) => channel.send(Object.assign({t: 'stats', efbPage: what, key: this.key,
            time: new Date().toISOString()}, extra || {}));
        // Tablets: the object with navigateTo and its page. OIS: an object whose page holds one of the EFB's page
        // names and can be set.
        const pages = () => typeof EEfbPages !== 'undefined' && EEfbPages ? Object.values(EEfbPages) : [];
        const find = () => Hook.caught('efb') || Hook.search(instrument, (o) => {
            const p = o.page;
            if (!p || typeof p !== 'object' || typeof p.get !== 'function' || typeof p.sub !== 'function') return false;
            if (typeof o.navigateTo === 'function') return true;
            return typeof p.set === 'function' && pages().indexOf(p.get()) >= 0;
        });
        const go = (page) => typeof efb.navigateTo === 'function' ? efb.navigateTo(page)
            : typeof efb.setPage === 'function' ? efb.setPage(page) : efb.page.set(page);

        // Settings only exists on the tablet of the pilot's own preferred seat: never followed, never announced,
        // and a tablet showing it's left there.
        const own = (page) => typeof EEfbPages !== 'undefined' && !!EEfbPages && page === EEfbPages.SETTINGS;
        let efb = null, peer = null, peerAt = 0, localAt = 0, applying = null, timer = null;
        const apply = () => {
            timer = null;
            if (!efb || peer === null) return;
            const now = Date.now();
            const wait = Math.max(QUIET - (now - (this._pointerAt || 0)), OWN - (now - localAt));
            if (wait > 0) { timer = setTimeout(apply, wait + 50); return; }
            if (localAt > peerAt) return;            // this pilot moved since: theirs goes across
            const cur = efb.page.get();
            if (cur === peer || own(cur) || own(peer)) return;
            applying = peer;
            try { go(peer); } catch (e) { applying = null; log('failed', {error: String(e)}); return; }
            log('followed', {from: cur, to: peer});
        };
        this._onPeerPage = (page, beat) => {
            if (typeof page !== 'string' || !page || own(page)) return;
            if (beat && this._role === 'master') return;
            peer = page;
            peerAt = Date.now();
            if (!timer) timer = setTimeout(apply, QUIET);
        };
        const start = () => {
            efb.page.sub((v) => {
                if (v === applying) { applying = null; return; }
                localAt = Date.now();
                if (!own(v)) channel.send({t: 'efbpage', key: this.key, page: v});
            });
            setInterval(() => {
                if (this._sync === 'live' && this._role === 'master' && !own(efb.page.get()))
                    channel.send({t: 'efbpage', key: this.key, page: efb.page.get(), beat: true});
            }, BEAT);
            log('found', {page: efb.page.get(), how: typeof efb.navigateTo === 'function' ? 'navigateTo'
                : typeof efb.setPage === 'function' ? 'setPage' : 'page.set', settingsPage: typeof EEfbPages !== 'undefined' && EEfbPages ? EEfbPages.SETTINGS : null});
        };
        let tries = 0;
        const look = setInterval(() => {
            try { efb = find(); } catch (e) { efb = null; }
            if (efb) { clearInterval(look); start(); }
            else if (++tries === 60) log('not found yet, waiting for a click on this tablet');
        }, 1000);
    }

    // The EFB renders its parts and keeps no reference to them, so they can't be searched for. Instead some of
    // their methods, ones the EFB calls by name, are wrapped: the first call tells which object it's.
    static catchEfb(pagesOnly) {
        if (window.__fscCatch) return;
        const caught = window.__fscCatch = {};
        const grab = (get, slot, methods, getters) => {
            let cls = null;
            try { cls = get(); } catch (e) { cls = null; }
            if (!cls || !cls.prototype) return;
            const proto = cls.prototype;
            for (const m of methods) {
                const f = proto[m];
                if (typeof f !== 'function' || f.__fsc) continue;
                const w = function () { if (!caught[slot]) caught[slot] = this; return f.apply(this, arguments); };
                w.__fsc = true;
                proto[m] = w;
            }
            for (const g of getters || []) {
                const d = Object.getOwnPropertyDescriptor(proto, g);
                if (!d || typeof d.get !== 'function' || d.get.__fsc) continue;
                const get0 = d.get;
                const w = function () { if (!caught[slot]) caught[slot] = this; return get0.call(this); };
                w.__fsc = true;
                Object.defineProperty(proto, g, Object.assign({}, d, {get: w}));
            }
        };
        // Tablets: navigateTo, goBack. OIS: setPage, getPageName.
        grab(() => EFB, 'efb', ['navigateTo', 'goBack', 'updateInputsVirtualKeyboard', 'closeVirtualKeyboard',
            'setPage', 'getPageName', 'hideOSK'], ['side']);
        if (pagesOnly) return;
        // Random failures: drawn only on the pilot in control's aircraft while in a session.
        try {
            const proto = FailureManagerController.prototype, draw = proto.startRandomDynamicFailure;
            if (typeof draw === 'function' && !draw.__fscDraw) {
                const w = function () {
                    if (window.__fscSync === 'live' && window.__fscRole !== 'master') return;
                    return draw.apply(this, arguments);
                };
                w.__fscDraw = true;
                proto.startRandomDynamicFailure = w;
            }
        } catch (e) { /* no failure manager in this EFB */ }
        grab(() => FailureManagerController, 'failures',
            ['sendToWasm', 'start', 'reset', 'isActive', 'getMode', 'getCanBeStarted', 'getArmedIds', 'startRandomDynamicFailure', 'hasList']);
        grab(() => EFBSettings, 'settings', ['getPreferredSeat', 'setPreferredSeat', 'updateAutoBrightness']);
    }

    static caught(slot) { return (window.__fscCatch && window.__fscCatch[slot]) || null; }

    // Looks through the instrument's objects (not the page's elements) for the first that passes.
    static search(root, test) {
        const seen = new Set();
        const queue = [[root, 0]];
        while (queue.length && seen.size < 30000) {
            const [o, d] = queue.shift();
            if (!o || typeof o !== 'object' || seen.has(o)) continue;
            seen.add(o);
            if (typeof Node !== 'undefined' && o instanceof Node) continue;
            try { if (test(o)) return o; } catch (e) { /* a getter that throws */ }
            if (d >= 8) continue;
            let keys;
            try { keys = Object.keys(o); } catch (e) { continue; }
            for (const k of keys) {
                let v;
                try { v = o[k]; } catch (e) { continue; }
                if (v && typeof v === 'object') queue.push([v, d + 1]);
            }
        }
        return null;
    }

    // A350 EFB: the pilot's seat (chosen in the app) set on the EFB's own preferred-seat option, the way its
    // settings page does it.
    _setSeat(instrument, channel, seat) {
        if (seat !== 'cpt' && seat !== 'fo') return;
        this._seatWanted = seat;
        if (this._seatTimer) { if (this._seatAttempt) this._seatAttempt(); return; }
        const log = (what, extra) => channel.send(Object.assign({t: 'stats', efbSeat: what, key: this.key,
            seat: this._seatWanted, time: new Date().toISOString()}, extra || {}));
        const shared = () => typeof SharedSettings !== 'undefined' && typeof ESharedSettingKey !== 'undefined';
        let tries = 0, steady = false;
        const attempt = () => {
            const want = this._seatWanted;
            // The settings component when caught (it also updates what its page shows), else the setting itself,
            // which is all its setter writes besides.
            const opts = Hook.caught('settings');
            let cur;
            try {
                cur = opts && typeof opts.getPreferredSeat === 'function' ? opts.getPreferredSeat()
                    : shared() ? SharedSettings.get(ESharedSettingKey.PREFERRED_SEAT) : undefined;
            } catch (e) { cur = undefined; }
            if (cur === undefined) {
                if (++tries >= 30) { clearInterval(this._seatTimer); this._seatTimer = null; log('not found'); }
                return;
            }
            if (!steady) {
                // Found: keep checking every 5 s, so a seat changed in the EFB is put back.
                steady = true;
                clearInterval(this._seatTimer);
                this._seatTimer = setInterval(attempt, 5000);
            }
            if ((want === 'fo') === (cur === 'fo')) {
                if (this._seatLogged !== want) { this._seatLogged = want; log('already set', {current: cur}); }
                return;
            }
            this._seatLogged = want;
            const value = want === 'fo' ? 'fo'
                : (typeof SEAT_VALUES !== 'undefined' && SEAT_VALUES && SEAT_VALUES.cpt) || 'cpt';
            try {
                if (opts && typeof opts.setPreferredSeat === 'function') {
                    opts.setPreferredSeat(value);
                } else {
                    if (shared()) SharedSettings.set(ESharedSettingKey.PREFERRED_SEAT, value);
                    SimVar.SetSimVarValue('L:INI_PREFERRED_SEAT', 'Number', want === 'fo' ? 1 : 0);
                }
                log('set', {from: cur, to: value, how: opts ? 'settings' : 'shared setting'});
            } catch (e) { log('failed', {error: String(e)}); }
        };
        this._seatAttempt = attempt;
        this._seatTimer = setInterval(attempt, 2000);
        attempt();
    }

    // A350 failures. The tablet's failure manager starts and resets every failure (by hand, instant or drawn at
    // random) with one call to the aircraft: FAILURE_MANAGER_TOGGLE_FAILURE {id, shouldFail}.
    _syncFailures(instrument, channel) {
        if (this._failStarted) return;
        this._failStarted = true;
        const EVENT = 'FAILURE_MANAGER_TOGGLE_FAILURE';
        const log = (what, extra) => channel.send(Object.assign({t: 'stats', efbFailure: what, key: this.key,
            time: new Date().toISOString()}, extra || {}));
        const C = window.Coherent;
        if (!C || typeof C.call !== 'function') { log('no coherent'); return; }

        // One wrapper per window, each hook in it listens.
        if (!C.call.__fscOriginal) {
            const original = C.call;
            const wrapped = function (method, event, payload) {
                if (event === EVENT && typeof payload === 'string') {
                    window.__fscWasmMethod = method;
                    if (!window.__fscFailApplying) {
                        try {
                            const p = JSON.parse(payload);
                            if (p && p.id !== undefined)
                                (window.__fscFailOut || []).forEach(fn => { try { fn(p.id, !!p.shouldFail); } catch (e) {} });
                        } catch (e) {}
                    }
                }
                return original.apply(this, arguments);
            };
            wrapped.__fscOriginal = original;
            C.call = wrapped;
        }
        window.__fscFailOut = window.__fscFailOut || [];
        window.__fscFailOut.push((id, fail) => {
            this._failLocalAt = Date.now();
            const live = this._sync === 'live';
            if (live) channel.send({t: 'failure', id: JSON.stringify(id), fail: fail});
            log((fail ? 'started here' : 'reset here') + (live ? ', sent' : ', no session'), {id: id});
        });

        let ctl = null;
        const find = () => {
            if (ctl) return ctl;
            const c = Hook.caught('failures');
            if (c && typeof c.sendToWasm === 'function' && c.active instanceof Map) ctl = c;
            if (ctl && !ctl.__fscFound) { ctl.__fscFound = true; log('found'); }
            return ctl;
        };

        const apply = (id, fail) => {
            const c = find();
            if (c) {
                const active = c.isActive(id);
                if (!!active.get() === fail) return false;
                window.__fscFailApplying = true;
                try { c.sendToWasm(EVENT, {id: id, shouldFail: fail}); }
                finally { window.__fscFailApplying = false; }
                active.set(fail);
                if (!fail && typeof EFailureMode !== 'undefined') c.getMode(id).set(EFailureMode.DISABLED);
                return true;
            }
            // No failure manager found: the same call, straight to the aircraft.
            const method = window.__fscWasmMethod
                || (typeof ECoherentMethods !== 'undefined' && ECoherentMethods.COMM_BUS_WASM_CALLBACK);
            if (!method) { log('cannot apply', {id: id}); return false; }
            this._failApplied = this._failApplied || new Set();
            const k = JSON.stringify(id);
            if (this._failApplied.has(k) === fail) return false;
            if (fail) this._failApplied.add(k); else this._failApplied.delete(k);
            window.__fscFailApplying = true;
            try { C.call.__fscOriginal.call(C, method, EVENT, JSON.stringify({id: id, shouldFail: fail})); }
            finally { window.__fscFailApplying = false; }
            return true;
        };

        const parse = (v) => { try { return JSON.parse(v); } catch (e) { return undefined; } };
        this._onPeerFailure = (msg) => {
            if (typeof msg.id === 'string') {
                const id = parse(msg.id);
                if (id === undefined) return;
                if (apply(id, !!msg.fail)) log(msg.fail ? 'started from the other pilot' : 'reset from the other pilot', {id: id});
            } else if (Array.isArray(msg.list)) {
                // A change made here a moment ago may not have reached the other PC yet.
                if (Date.now() - (this._failLocalAt || 0) < 5000) return;
                for (const v of msg.list) {
                    const id = parse(v);
                    if (id !== undefined && apply(id, true)) log('started to match the pilot in control', {id: id});
                }
            }
        };

        let tries = 0;
        const timer = setInterval(() => {
            const c = find();
            if (!c && ++tries === 60) log('failure manager not caught yet: failures go straight to the aircraft');
            if (!c || this._sync !== 'live' || this._role !== 'master') return;
            const list = [];
            for (const [id, subject] of c.active) if (subject && subject.get()) list.push(JSON.stringify(id));
            if (list.length) channel.send({t: 'failure', list: list});
        }, 10000);
        find();
    }

    // The aircraft's Extras file: values this display keeps in its own store, the same on both PCs.
    _keepPages(pages) {
        const own = pages.filter((p) => p.screen === this.key || p.screen === this.key.split('|')[0]);
        const text = JSON.stringify(own);
        if (text === this._pagesText) return;
        this._pagesText = text;
        if (this._storePages) { this._storePages.stop(); this._storePages = null; }
        if (own.length) this._storePages = new StorePages(own);
        this._clicksKnowPages();
    }

    _clicksKnowPages() { if (this._pointer) this._pointer.usePages(this._storePages || null); }

    // What the aircraft's Extras file says about this display besides its pages.
    _extras(msg, channel) {
        const here = (screen) => screen === this.key || screen === this.key.split('|')[0];
        if (this._pointer) this._pointer.setPrivate(msg.private || []);
        if (this._pointer) this._pointer.openFields(!!msg.avionics);
        const route = (msg.tabs || []).filter((t) => here(t.screen) && t.router === 'react')[0];
        if (route) ReactRoute.shown = route.on || '';
        if (this._pointer) this._pointer.useRoute(route ? ReactRoute : null);
        this._clicksKnowPages();

        const lines = msg.keyboard && this._pointer && (msg.keyboard.fields || []).some(here) ? msg.keyboard : null;
        if (this._line && (!lines || this._line._pointer !== this._pointer)) { this._line.stop(); this._line = null; }
        if (lines && !this._line) this._line = new OwnLine(lines, this._pointer);

        TabletOrders.watch(msg.orders || [], (name, value) => { if (this._sync === 'live') channel.send({t: 'order', name: name, value: value}); });
        const typed = msg.keyboard && msg.keyboard.screen && here(msg.keyboard.screen) ? msg.keyboard : null;
        const text = JSON.stringify(typed);
        if (text !== this._typedText) {
            this._typedText = text;
            if (this._typed) { this._typed.stop(); this._typed = null; }
            if (typed) this._typed = new TypedKeys(typed, (line) => channel.send({t: 'field', field: 'keyboard', value: line}), this._press);
        }

        const same = {
            tabs: (msg.tabs || []).filter((t) => here(t.screen)),
            avionics: msg.avionics && here(msg.avionics.screen) ? msg.avionics : null,
            own: msg.private || []
        };
        const sameText = same.tabs.length || same.avionics ? JSON.stringify(same) : '';
        if (sameText !== (this._sameText || '')) {
            this._sameText = sameText;
            if (this._same) { this._same.stop(); this._same = null; }
            if (sameText) {
                this._same = new SameDisplays(same, (data) => channel.send({t: 'displays', key: this.key, data: data}),
                    () => channel.send({t: 'touched'}));
                if (this._sync) this._same.state(this._sync, this._mine !== false);
            }
        }

        const mine = (msg.fields || []).filter((f) => here(f.screen));
        const fields = mine.map((f) => f.field);
        const events = {};
        const setups = {};
        mine.forEach((f) => { if (f.event) events[f.field] = f.event; setups[f.field] = f; });
        if (fields.length && !this._fields) this._fields = new SessionFields((f, v) => channel.send({t: 'field', field: f, value: v}));
        if (this._fields) this._fields.configure(fields, events, setups);
    }

    // A tablet without the helper's keyboard: what is typed into its text fields goes across key by key.
    _shareTyping() {
        const share = (name) => {
            const field = Pointer.textField(document.activeElement);
            const at = Pointer.KEY_NAMES.indexOf(name);
            if (!field || at < 0 || !this._pointer || this._pointer.isPrivate(field)) return;
            if (name !== 'ENTER' && (field.readOnly || field.disabled)) return;     // it didn't take the key here either
            this._pointer.captureText(at);
        };
        // ENTER can come as either event or as both, it counts once
        let entered = 0;
        const enter = () => {
            if (Date.now() - entered > 100) share('ENTER');
            entered = Date.now();
        };
        const press = (ev) => {
            const which = ev.which || ev.charCode || ev.keyCode;
            if (ev.selfEmit) return;
            if (which === 13) enter();
            else if (which >= 32) share(Pointer.keyName(0, false, String.fromCharCode(which)));
        };
        const down = (ev) => {
            const which = ev.which || ev.keyCode;
            if (ev.selfEmit) return;
            if (which === 13) enter();
            else if (which === 8) share('BACKSPACE');
        };
        const left = (ev) => {
            const p = this._pointer;
            const field = Pointer.textField(ev.target);
            if (field && p && p.opensFields() && !p.isOpened(field) && !p.isPrivate(field)) p.captureText(Pointer.KEY_NAMES.indexOf('ESC'));
        };
        document.addEventListener('keypress', press, true);
        document.addEventListener('keydown', down, true);
        document.addEventListener('focusout', left, true);
        this._unwatch = () => {
            document.removeEventListener('keypress', press, true);
            document.removeEventListener('keydown', down, true);
            document.removeEventListener('focusout', left, true);
        };
    }

    /* The app filters the same way, or a panel captures gestures the app then drops. */
    _configure(pointerKeys, instrument, channel) {
        const id = this.key.split('|')[0];
        const want = pointerKeys.indexOf(this.key) >= 0 || pointerKeys.indexOf(id) >= 0;
        if (want && !this._pointerMode) {
            const first = window.fscPointer;
            // One pointer instrument per document, the first to opt in wins, but any number of displays the
            // aircraft draws itself, which PMDG puts four or five to a page.
            if (first && first.key !== this.key && !this._wasm && !first.isWasm()) {
                console.warn('[FsCopilot] [Hook] Pointer already owned by ' + first.key +
                    '; ' + this.key + ' stays in events mode');
                return;
            }
            if (!first || first.key !== this.key) {
                this._pointer = new Pointer(instrument, this.key, this._glass);
                if (!first) window.fscPointer = this._pointer;
                (window.fscPointers || (window.fscPointers = [])).push(this._pointer);
                if (this._wasm) this._pointer.useWasm(this._wasm);
                if (this._wasm) this._pointer.onHeld((ev) => this._events._onMouseMove(ev));
                const ini = this._glass && !this._wasm;     // the iniBuilds cursors, not another aircraft's
                this._pointer.onCapture((m) => {
                    this._pointerAt = Date.now();
                    if (ini && m.k === 'press' && !Pointer.isKey(m)) {
                        RemotePointer.rememberOwn();
                        if (this._sync === 'live') RemotePointer.repeatOwn(this.key, m, this._pointer);
                    }
                    // Test mode only: this PC's own MFD click selects the screen for the mirrored cursor. A380:
                    // each pilot has a whole MFD, so the replay (on the other MFD) selects it, selecting here too
                    // would move the cursor away and back with every click.
                    if (window.__fscLoopback && ini && !/^DU_A380/.test(String(this.key))) RemotePointer.selectBy(this.key, m);
                    channel.send({t: 'pointer', msg: m});
                    this._logClick(channel, 'sent', m);
                });
                this._pointer.onPrivate(() => channel.send({t: 'touched'}));
                this._pointer.onDone((m, result, page, waited) => {
                    if (m.id) channel.send({t: 'done', id: m.id, r: result, page: page, waited: waited});
                });
                this._pointer.onReplay((m) => {
                    this._pointerAt = Date.now();
                    this._logClick(channel, 'replayed', m);
                    if (ini && !Pointer.isKey(m) && !Pointer.isText(m)) RemotePointer.makeReady(this.key, m);
                    if (ini) RemotePointer.selectBy(this.key, m);
                    if (ini && (m.k === 'press' || m.k === 'drag') && !Pointer.isKey(m)) RemotePointer.restoreOwn();
                    if (this._glass && this._remote && m.k === 'press' && !Pointer.isKey(m)) {
                        this._remote.update('', m.nx, m.ny, 'mousedown');
                    }
                });
                // The tablets (iniEfbA350V2_*) and the OIS screens (iniEfbA350|cpt, |fo) are web pages with their
                // own text fields: their keys travel as text and are typed into the field at the same place on the
                // other side, never pressed on the cockpit keyboard.
                const tablet = /^iniEfbA350(V2_|\|)|^iniEfbA380(Ext|Int)_/.test(this.key);
                if (ini || tablet) {
                    this._keyLink = new KeyLink(this.key, (side, key) => {
                        if (!this._pointer) return;
                        if (tablet) this._pointer.captureText(key);
                        else this._pointer.captureKey(side, key);
                    });
                    this._pointer.useKeys(this._keyLink);
                    if (tablet) this._watchFields(channel);
                    if (tablet) this._followPages(instrument, channel);
                } else if (!this._wasm) {
                    this._shareTyping();
                    if (/^iniEfbA340/i.test(this.key)) this._followPages(instrument, channel);
                }
            }
            this._pointerMode = true;
            console.log('[FsCopilot] [Hook] Pointer mode on for ' + this.key);
        } else if (!want && this._pointerMode) {
            this._pointerMode = false;
            if (this._pointer) {
                this._pointer.stop();
                window.fscPointers.splice(window.fscPointers.indexOf(this._pointer), 1);
                if (window.fscPointer === this._pointer) window.fscPointer = window.fscPointers[0] || null;
                this._pointer = null;
                if (this._keyLink) { this._keyLink.stop(); this._keyLink = null; }
                if (this._unwatch) { this._unwatch(); this._unwatch = null; }
            }
            console.log('[FsCopilot] [Hook] Pointer mode off for ' + this.key + '; events mode restored');
        }
    }
}

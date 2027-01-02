/*
 * Captures gestures on an instrument as fractions of its bounding rect, and
 * replays the peer's gestures at the same fractions.
 *
 * Only adds listeners and dispatches events; stop() removes everything it added.
 * The lock overlay stays up only while the app keeps renewing the sync state.
 * While a replay runs it blocks without painting: a veil over every drag would
 * cover the instrument at the moment the pilot is watching it change.
 *
 * Coherent GT is Chrome 49: MouseEvent only, no optional chaining, no ??, no class fields.
 */
class Pointer {
    // glass: a Wasm display. It samples the mouse, so it needs a hover first and a real hold.
    constructor(instrument, key, glass) {
        this._instrument = instrument;
        this.key = key;
        this._glass = glass === true;
        this._replayFns = [];
        this._listeners = [];
        this._captureFns = [];
        this._doneFns = [];
        this._more = 0;             // gestures for this display still waiting in the app
        // echo: our own replayed events seen by capture, two per replayed press.
        this._stats = {captured: 0, replayed: 0, missed: 0, echo: 0, outside: 0, locked: 0, stalled: 0};
        this._pendingDown = null;
        this._lastGestureEnd = 0;   // capture side: when the previous gesture ended

        this._queue = [];
        this._busy = false;
        this._pumping = false;
        this._deadman = null;
        this._lastReplayEnd = 0;    // replay side: when the previous gesture finished here
        this._replayStart = 0;      // when the current unbroken run of blocking began
        this._noticeTimer = null;

        this._overlay = new Overlay(() => this._rect());
        this._overlayMuted = false;
        this._debugHold = false;
        // One red warning per outage. While the app is down the channel closes on every
        // retry, and each close would otherwise show it again.
        this._warned = false;
        this._lostTimer = null;
        this._lastState = 0;
        this._syncState = 'none';
        this._role = 'master';

        // First, so that what isn't for this pilot gets no further: not to the aircraft, not to the other PC.
        ['mousemove', 'mousedown', 'mouseup', 'click'].forEach((type) => this._listen(document, type, (ev) => this._hold(ev)));
        this._listen(document, 'mousedown', (ev) => this._onDown(ev));
        this._listen(document, 'mousemove', (ev) => this._onMove(ev));
        this._listen(document, 'mouseup', (ev) => this._onUp(ev));
        this._hover = false;    // this PC's own mouse is on this display
        this._listen(document, 'mouseenter', (ev) => { if (!ev.selfEmit && (!this._about || this._instrument.contains(ev.target))) this._hover = true; });
        this._listen(document, 'mouseleave', (ev) => {
            if (!ev.selfEmit && (ev.target === this._instrument || ev.target === this._canvas(ev.target))) this._hover = false;
        });
        // When this PC's own mouse last moved here. The sim repeats the event for a mouse at rest: only a new place counts.
        this._ownAt = 0;
        this._listen(document, 'mousemove', (ev) => {
            if (!this._about || !this._about.follow || this._isOurs(ev) || !this._instrument.contains(ev.target)) return;
            if (ev.clientX === this._ownPx && ev.clientY === this._ownPy) return;
            this._ownPx = ev.clientX;
            this._ownPy = ev.clientY;
            this._ownAt = Date.now();
        });

        // No renewal means the app is gone, and a blocking overlay must not outlive it.
        this._watchdog = setInterval(() => {
            if (this._debugHold || this._overlayMuted) return;
            if (this._lastState && Date.now() - this._lastState > Pointer.STATE_DEADMAN_MS) {
                this._showLost();
            }
        }, 2000);

        // A fixed global, so it works even if every other handle is lost.
        window.fscUnlock = () => (window.fscPointers || [this]).forEach((p) => {
            p._overlayMuted = true;
            p._debugHold = false;
            p._clearLostTimer();
            p._endReplayNotice();
            p._overlay.remove();
        });

        // Debug: fscOverlay('connecting'|'degraded'|'replaying'|'lost'|'clear') holds a state.
        window.fscOverlay = (state) => {
            if (state === 'clear') {
                this._debugHold = false;
                this._overlay.remove();
                return 'cleared - next state renewal restores truth';
            }
            this._debugHold = true;
            this._overlay.apply(this._overlay.has(state) ? state : 'connecting');
            return 'holding ' + state + ' - fscOverlay(\'clear\') to release';
        };

        // Locked until the app sends the real state, which follows config immediately.
        this.updateState('connecting', 'master');

        const r = this._rect();
        console.log('[FsCopilot] [Pointer] Active on ' + this.key +
            ' rect=' + Math.round(r.width) + 'x' + Math.round(r.height));
    }

    onCapture(fn) { this._captureFns.push(fn); }

    // A350Keys. A typed key travels as a press with a marker button, because the app's queue carries nothing else:
    // button = 240 + side, hold = key number.
    useKeys(link) {
        this._keys = link;
        if (this._glass && !this._pageTimer && /^DU_A350_4$|^DU_A380_[45]$/.test(this.key)) this._watchPages();
    }

    // A display drawn by the aircraft (WASM) from the Extras file: {page: a variable, hover: yes or no}.
    useWasm(about) { this._about = about; }

    isWasm() { return !!this._about; }

    // "captain:" and "first_officer:", the lights that say whose cursor is on this display: mine, theirs or nobody.
    // Null without them: whoever moves the mouse.
    _holder() {
        const a = this._about, seat = window.__fscSeat;
        if (!a || !(a.cpt || a.fo) || !seat) return null;
        const lit = (name) => { try { return !!name && SimVar.GetSimVarValue(name, 'number') > 0.01; } catch (e) { return false; } };
        return lit(a[seat]) ? 'mine' : lit(a[seat === 'fo' ? 'cpt' : 'fo']) ? 'theirs' : 'nobody';
    }

    // Together, this pilot's mouse only works where their light is on. Alone the aircraft does as it always does.
    _hold(ev) {
        if (this._syncState !== 'live' || !this._about || this._isOurs(ev) || !this._instrument.contains(ev.target)) return;
        // A press that began with the light on also ends, even if it put the light out.
        if (ev.type === 'mouseup' && this._pendingDown) { this._upAt = Date.now(); return; }
        if (ev.type === 'click' && Date.now() - (this._upAt || 0) < 300) return;
        if (ev.type === 'mousemove' && this._pendingDown) return;
        const has = this._holder();
        if (!has || has === 'mine') return;
        ev.stopImmediatePropagation();
        if (ev.type === 'mousemove' && this._onHeld) this._onHeld(ev);      // the other pilot still sees the arrow
    }

    onHeld(fn) { this._onHeld = fn; }

    // "follow: yes": the display's own cursor goes where the other pilot's mouse is. False: it stays this pilot's,
    // whose mouse is moving or pressing here, and the other one gets the arrow.
    follow(nx, ny) {
        if (!this._about || !this._about.follow || typeof nx !== 'number' || typeof ny !== 'number') return false;
        const has = this._holder();
        if (has === 'mine' || has === 'nobody') return false;
        if (!has && (this._pendingDown || Date.now() - this._ownAt < Pointer.OWN_MOUSE_MS)) return false;
        if (this._busy) return true;    // their click is being replayed and brings its own moves
        const r = this._rect();
        if (!r.width || !r.height) return false;
        const x = r.left + nx * r.width, y = r.top + ny * r.height;
        this._fire(this._overlay.hitTest(x, y) || this._instrument, 'mousemove', x, y, 0, 0);
        return true;
    }

    static isKey(msg) { return msg.k === 'press' && msg.button > Pointer.KEY_BUTTON && msg.button <= Pointer.KEY_BUTTON + 2; }

    captureKey(side, key) {
        const now = Date.now();
        const gap = this._gapBefore(now);
        this._lastGestureEnd = now;
        this._emit({v: 5, k: 'press', key: this.key, nx: -1, ny: -1, ux: -1, uy: -1,
            hold: key, gap: gap, button: Pointer.KEY_BUTTON + side, x: this._keyPage(key)});
    }

    // The MFD page a key was typed on: the MFD this pilot clicked last. A key that opens a page belongs to none.
    _keyPage(key) {
        if (!this._glass || key >= Pointer.FIRST_PAGE_KEY) return '';
        if (this.key === 'DU_A350_4' && typeof this._ownX !== 'number') return '';
        const tag = this._pages(this._ownX);
        const m = /^m([12]):(\d+)$/.exec(tag);
        if (!m) return '';
        const seen = this._seen && this._seen[m[1]];
        if (!seen) return tag;
        const page = seen.page !== m[2] ? seen.page : (Date.now() - seen.at < Pointer.PAGE_NEW_MS && seen.before ? seen.before : m[2]);
        return 'm' + m[1] + ':' + page;
    }

    _watchPages() {
        this._seen = {};
        const look = () => {
            [0.25, 0.75].forEach((nx) => {
                const m = /^m([12]):(\d+)$/.exec(this._pages(nx));
                if (!m) return;
                const s = this._seen[m[1]];
                if (!s) this._seen[m[1]] = {page: m[2], before: '', at: Date.now()};
                else if (s.page !== m[2]) { s.before = s.page; s.page = m[2]; s.at = Date.now(); }
            });
        };
        look();
        this._pageTimer = setInterval(look, 50);
    }

    _replayKey(msg, done) {
        if (!this._keys) { this._stats.missed++; this._result = 'failed'; return -1; }
        this._keys.press(msg.button - Pointer.KEY_BUTTON, msg.hold, (ok) => {
            if (ok) this._stats.replayed++; else { this._stats.missed++; this._result = 'failed'; }
            done();
        });
        return 1000;
    }

    // Tablet typing. A key typed into a tablet field travels with the field's position (button = TEXT_BUTTON, hold
    // = key number), so the other tablet types it into the field at that place even if that field doesn't have the
    // focus there.
    captureText(key) {
        const now = Date.now();
        const gap = this._gapBefore(now);
        this._lastGestureEnd = now;
        let nx = -1, ny = -1;
        const el = Pointer.textField(document.activeElement);
        const r = this._rect();
        if (el && r.width && r.height) {
            const b = el.getBoundingClientRect();
            nx = Math.round(((b.left + b.width / 2 - r.left) / r.width) * 1e4) / 1e4;
            ny = Math.round(((b.top + b.height / 2 - r.top) / r.height) * 1e4) / 1e4;
        }
        this._emit({v: 5, k: 'press', key: this.key, nx: nx, ny: ny, ux: nx, uy: ny,
            hold: key, gap: gap, button: Pointer.TEXT_BUTTON});
    }

    // Displays made with the avionics framework: a field opens when it gets the focus and takes its text when it
    // loses it, and a replayed click moves no focus. So the field is opened and left here as well.
    openFields(on) { this._opens = on === true; if (!on) this._opened = null; }

    opensFields() { return this._opens === true; }

    // A field the other pilot is typing in: leaving it is their business.
    isOpened(el) { return !!el && el === this._opened; }

    _follow(target) {
        if (!this._opens) return;
        const field = Pointer.textField(target);
        const own = Pointer.textField(document.activeElement);
        if (own && own !== this._opened) return;        // this pilot is typing somewhere themself
        if (field && field === this._opened && field === own) return;
        if (!field || field.disabled) { this._leaveField(); return; }
        Pointer.withoutKeyboard(() => field.focus());
        this._opened = field;       // not before: the field it leaves is still the opened one
    }

    _leaveField() {
        const field = this._opened;
        if (field && document.activeElement === field) Pointer.withoutKeyboard(() => field.blur());
        this._opened = null;
    }

    // The page would ask the simulator for the keyboard, or give it back, but it's this pilot's to fly with.
    static withoutKeyboard(fn) {
        const ask = typeof Coherent === 'undefined' ? null : Coherent.trigger;
        if (!ask) { fn(); return; }
        Coherent.trigger = function (name) {
            if (name === 'FOCUS_INPUT_FIELD' || name === 'UNFOCUS_INPUT_FIELD') return undefined;
            return ask.apply(this, arguments);
        };
        try { fn(); } finally { Coherent.trigger = ask; }
    }

    // Parts of the page each pilot keeps to themselves (the Extras file's private:).
    setPrivate(ids) { this._private = ids || []; }

    // Such a click stays here, but what it changed on the displays (an imported route) is still this pilot's
    // choice.
    onPrivate(fn) { this._onPrivate = fn; }

    // A tablet made with React Router: its pages can be private too (/settings), and a click says which was open.
    useRoute(route) { this._route = route; }

    static ownPage(own, path) { return own.some((p) => p.charAt(0) === '/' && (path === p || String(path).indexOf(p + '/') === 0)); }

    isPrivate(el) {
        if (this._route && !this._route.on()) return true;    // switched off: everyone wakes their own
        const own = this._private || [];    // an id, or ".class"
        if (!own.length) return false;
        if (this._route) {
            if (Pointer.ownPage(own, this._route.get())) return true;
            // The button that opens one counts as well, or the other tablet would go there too.
            const a = el && el.closest && el.closest('a[href]');
            if (a && Pointer.ownPage(own, a.getAttribute('href'))) return true;
        }
        for (; el && el.nodeType === 1; el = el.parentElement) {
            if (el.id && own.indexOf(el.id) >= 0) return true;
            if (own.some((p) => p.charAt(0) === '.' && el.classList && el.classList.contains(p.slice(1)))) return true;
        }
        return false;
    }

    // The name of a key of the real keyboard, or undefined. char: the character it typed, when known.
    static keyName(which, shift, char) {
        if (char) {
            const c = char.toUpperCase();
            if (/^[A-Z0-9]$/.test(c)) return c;
            return Object.keys(Pointer.KEY_CHARS).filter((k) => Pointer.KEY_CHARS[k] === c)[0];
        }
        if (which === 8 || which === 46) return 'BACKSPACE';
        if (which === 13) return 'ENTER';
        if (which === 32) return 'SPACE';
        if ((!shift && which >= 48 && which <= 57) || (which >= 65 && which <= 90)) return String.fromCharCode(which);
        if (which >= 96 && which <= 105) return String.fromCharCode(which - 48);
        if (which === 107 || (shift && which === 187)) return 'PLUS';
        if (which === 109 || (!shift && which === 189)) return 'MINUS';
        if (which === 110 || (!shift && which === 190)) return 'DECIMAL';
        if (which === 111 || (!shift && which === 191)) return 'SLASH';
        return undefined;
    }

    static isText(msg) { return msg.k === 'press' && msg.button === Pointer.TEXT_BUTTON; }

    // A text field, or null: buttons, boxes and sliders are inputs too but take no typing.
    static textField(el) {
        if (!el || !el.tagName) return null;
        if (el.tagName === 'TEXTAREA') return el;
        if (el.tagName !== 'INPUT') return null;
        return /^(button|checkbox|radio|submit|reset|range|file|image|color|hidden)$/i.test(el.type || '') ? null : el;
    }

    _replayText(msg, done) {
        const name = Pointer.KEY_NAMES[msg.hold];
        if (name === 'ESC') {       // the other pilot left the field
            this._leaveField();
            this._stats.replayed++;
            setTimeout(done, Pointer.TEXT_STEP_MS);
            return Pointer.TEXT_STEP_MS;
        }
        let el = null;
        const r = this._rect();
        if (msg.nx >= 0 && r.width && r.height) {
            const hit = this._overlay.hitTest(Math.round(r.left + msg.nx * r.width), Math.round(r.top + msg.ny * r.height));
            el = Pointer.textField(hit) || (hit && hit.querySelector ? Pointer.textField(hit.querySelector('input,textarea')) : null);
        }
        if (!el) el = Pointer.textField(document.activeElement);
        if (!el || !name || el.disabled) { this._stats.missed++; return -1; }
        const ch = name.length === 1 ? name : Pointer.KEY_CHARS[name];
        const old = String(el.value == null ? '' : el.value);
        let value = old;
        if (name === 'BACKSPACE') value = old.slice(0, -1);
        else if (ch && !(el.maxLength > 0 && old.length >= el.maxLength)) value = old + ch;
        try {
            if (value !== old) {
                // The native setter, so a page that wraps .value still sees the change.
                const proto = el.tagName === 'TEXTAREA' ? HTMLTextAreaElement.prototype : HTMLInputElement.prototype;
                const d = Object.getOwnPropertyDescriptor(proto, 'value');
                if (d && d.set) d.set.call(el, value); else el.value = value;
                el.dispatchEvent(new Event('input', {bubbles: true}));
                el.dispatchEvent(new Event('change', {bubbles: true}));
                if (el === this._opened && el.setSelectionRange) el.setSelectionRange(value.length, value.length);
            }
            if (name === 'ENTER') {
                Pointer.withoutKeyboard(() => ['keydown', 'keypress', 'keyup'].forEach((t) => {
                    const e = new Event(t, {bubbles: true, cancelable: true});
                    e.key = 'Enter'; e.keyCode = 13; e.which = 13; e.selfEmit = true;
                    el.dispatchEvent(e);
                }));
            }
            this._stats.replayed++;
        } catch (e) {
            console.warn('[FsCopilot] [Pointer] Tablet text replay failed: ' + e);
            this._stats.missed++;
        }
        setTimeout(done, Pointer.TEXT_STEP_MS);
        return Pointer.TEXT_STEP_MS;
    }

    // Called when a gesture ends: fn(msg, result, page, waited). The app sends the next one only then, so all
    // displays keep one order. result: ok, failed (key), missed (nothing there), page (skipped: the MFD never
    // showed the page it was made on), stalled.
    onDone(fn) { this._doneFns.push(fn); }

    _report(msg, result) {
        const page = this._glass && msg.x ? this._pagesOf(msg) : '';
        for (let i = 0; i < this._doneFns.length; i++) {
            try { this._doneFns[i](msg, result, page, msg.waited || 0); } catch (e) { /* must not break replay */ }
        }
    }

    // The page now on the MFD a gesture was made on. A key has no position: its own tag names the MFD.
    _pagesOf(msg) {
        const m = Pointer.isKey(msg) && /^m([12]):/.exec(msg.x || '');
        return this._pages(m ? (m[1] === '1' ? 0.25 : 0.75) : Pointer.startX(msg));
    }

    static startX(msg) { return msg.k === 'drag' && msg.path && msg.path.length ? msg.path[0][1] : msg.nx; }

    // Called with every gesture as it starts replaying, in order.
    onReplay(fn) { this._replayFns.push(fn); }

    stats() {
        const s = Object.assign({}, this._stats);
        const r = this._rect();
        s.rect = [Math.round(r.width), Math.round(r.height)];
        s.queued = this._queue.length;
        return s;
    }

    stop() {
        if (this._pageTimer) clearInterval(this._pageTimer);
        this._pageTimer = null;
        for (let i = 0; i < this._listeners.length; i++) {
            const l = this._listeners[i];
            l[0].removeEventListener(l[1], l[2], true);
        }
        this._listeners = [];
        this._captureFns = [];
        this._replayFns = [];
        this._doneFns = [];
        this._more = 0;
        this._pendingDown = null;
        this._queue = [];
        this._busy = false;
        this._disarm();
        this._endReplayNotice();
        clearInterval(this._watchdog);
        this._clearLostTimer();
        this._overlay.remove();
    }

    /* Sync state -> overlay --------------------------------------------------- */

    updateState(sync, role) {
        this._syncState = sync;
        this._role = role;
        this._lastState = Date.now();
        this._warned = false;
        this._clearLostTimer();
        if (this._debugHold) return; // a forced debug overlay outranks real state
        if (sync === 'live' || sync === 'none') this._overlayMuted = false;
        this._refreshOverlay(false);
    }

    /* Blocks only while the state is fresh: connecting on both sides, degraded on the
     * slave, and a replay in progress. The red warning runs on its own timer. */
    _refreshOverlay(fromReplay) {
        if (this._debugHold) return;
        if (this._overlayMuted) { this._overlay.remove(); return; }
        if (fromReplay && this._overlay.showing() === 'lost') return;

        const fresh = this._lastState > 0 && Date.now() - this._lastState <= Pointer.STATE_DEADMAN_MS;
        let want = null;
        if (fresh && this._syncState === 'connecting') want = 'connecting';
        else if (fresh && this._syncState === 'degraded' && this._role === 'slave') want = 'degraded';
        else if (fresh && (this._busy || this._queue.length || this._waitingInApp())) want = this._replayOverlay();

        // A connecting or degraded lock never holds the screens for long: if the link stays in that state, the
        // pilot gets the screen back (a stuck state locked a co-pilot out of every screen once). It locks again
        // only after the link has been live or ended.
        if (want === 'connecting' || want === 'degraded') {
            if (!this._blockSince) this._blockSince = Date.now();
            else if (Date.now() - this._blockSince > Pointer.BLOCK_MAX_MS) {
                console.log('[FsCopilot] [Pointer] ' + want + ' for ' + Math.round((Date.now() - this._blockSince) / 1000) +
                    ' s on ' + this.key + ': unlocking the screen');
                this._blockSince = 0;
                this._overlayMuted = true;
                this._overlay.remove();
                this._endReplayNotice();
                return;
            }
        } else this._blockSince = 0;

        if (want) this._overlay.apply(want);
        else this._overlay.remove();
        if (want !== 'replayingQuiet' && want !== 'replaying') this._endReplayNotice();
    }

    // More gestures for this display are waiting in the app: stay locked between them, but never on an old count
    // (the app may have dropped them).
    _waitingInApp() { return this._more > 0 && Date.now() - this._moreAt < Pointer.MORE_MAX_MS; }

    /* Silent until the block outlasts any one gesture. Its own timer, because
     * _refreshOverlay runs when a gesture starts or finishes and a long drag does neither. */
    _replayOverlay() {
        if (!this._replayStart) {
            this._replayStart = Date.now();
            this._noticeTimer = setTimeout(() => {
                this._noticeTimer = null;
                this._refreshOverlay(true);
            }, Pointer.REPLAY_NOTICE_MS);
        }
        return Date.now() - this._replayStart >= Pointer.REPLAY_NOTICE_MS
            ? 'replaying' : 'replayingQuiet';
    }

    _endReplayNotice() {
        this._replayStart = 0;
        if (!this._noticeTimer) return;
        clearTimeout(this._noticeTimer);
        this._noticeTimer = null;
    }

    /* The app says goodbye before a deliberate quit, so only an unannounced close warns. */
    linkClosed(deliberate) {
        this._lastState = 0;
        if (this._overlayMuted || this._debugHold) return;
        if (deliberate) {
            this._clearLostTimer();
            this._overlay.remove();
            return;
        }
        this._showLost();
    }

    /* Non-blocking, but it still covers the display, so it retracts after a while. */
    _showLost() {
        if (this._warned) return;
        this._warned = true;
        this._overlay.apply('lost');
        this._lostTimer = setTimeout(() => {
            this._lostTimer = null;
            // A state that arrived meanwhile may have replaced it.
            if (this._overlay.showing() === 'lost') this._overlay.remove();
        }, Pointer.LOST_LINGER_MS);
    }

    _clearLostTimer() {
        if (!this._lostTimer) return;
        clearTimeout(this._lostTimer);
        this._lostTimer = null;
    }

    /* Capture ----------------------------------------------------------------- */

    _rect() {
        try { return this._instrument.getBoundingClientRect(); }
        catch (e) { return {left: 0, top: 0, width: 0, height: 0}; }
    }

    _emit(msg) {
        this._stats.captured++;
        for (let i = 0; i < this._captureFns.length; i++) {
            try { this._captureFns[i](msg); } catch (e) { /* a bad consumer must not break capture */ }
        }
    }

    /* selfEmit marks our replayed events; isTrusted catches anything else synthetic. */
    _isOurs(ev) {
        return ev.selfEmit === true || ev.isTrusted === false;
    }

    _normalise(ev) {
        const r = this._rect();
        if (!r.width || !r.height) return null;
        return {
            nx: Math.round(((ev.clientX - r.left) / r.width) * 1e4) / 1e4,
            ny: Math.round(((ev.clientY - r.top) / r.height) * 1e4) / 1e4
        };
    }

    /* Capped, so a long pause or an outage does not replay at full length. */
    _gapBefore(at) {
        if (!this._lastGestureEnd) return 0;
        const gap = at - this._lastGestureEnd;
        if (gap < 0) return 0;
        return gap > Pointer.GAP_MAX_MS ? Pointer.GAP_MAX_MS : gap;
    }

    /* Tests the target, not the point: in a document with several instruments, a click
     * on a neighbour is synced by element name and would otherwise actuate twice. */
    _inside(ev, n) {
        const t = ev.target;
        const lock = this._overlay.element();
        if (t && lock && (t === lock || (typeof lock.contains === 'function' && lock.contains(t)))) {
            this._stats.locked++;
            return false;
        }
        let inside;
        if (t && t.nodeType === 1 && typeof this._instrument.contains === 'function') {
            inside = this._instrument.contains(t);
        } else {
            const tol = Pointer.EDGE_TOLERANCE;
            inside = n.nx >= -tol && n.nx <= 1 + tol && n.ny >= -tol && n.ny <= 1 + tol;
        }
        if (!inside) this._stats.outside++;
        return inside;
    }

    _onDown(ev) {
        if (this._isOurs(ev)) { this._stats.echo++; return; }
        const n = this._normalise(ev);
        if (!n) return;
        if (!this._inside(ev, n)) return;
        this._skipUp = this.isPrivate(ev.target);
        if (this._skipUp) { if (this._onPrivate) this._onPrivate(); return; }
        if (this._keys) this._keys.focus();
        this._ownX = n.nx;
        const line = this._line ? this._line.now() : null;    // now: the click empties it
        this._pendingDown = {
            nx: n.nx, ny: n.ny,
            x: ev.clientX, y: ev.clientY,        // raw, for the pixel thresholds
            lastX: ev.clientX, lastY: ev.clientY,
            at: Date.now(), lastAt: 0,
            button: ev.button,
            el: this._withLine(this._describe(ev.target), line),
            // Now, not at the release: the aircraft opens the next page 0.25 s after the press.
            pages: this._glass ? this._pages(n.nx) : '',
            travelled: 0,
            path: [[0, n.nx, n.ny]]
        };
    }

    _onMove(ev) {
        const d = this._pendingDown;
        if (!d) return;
        if (this._isOurs(ev)) return;

        const far = Math.abs(ev.clientX - d.x) + Math.abs(ev.clientY - d.y);
        if (far > d.travelled) d.travelled = far;

        const dt = Date.now() - d.at;
        if (dt - d.lastAt < Pointer.DRAG_SAMPLE_MS) return;
        if (Math.abs(ev.clientX - d.lastX) + Math.abs(ev.clientY - d.lastY) < Pointer.DRAG_MIN_STEP_PX) return;

        const n = this._normalise(ev);
        if (!n) return;
        d.lastX = ev.clientX;
        d.lastY = ev.clientY;
        d.lastAt = dt;
        if (d.path.length < Pointer.DRAG_MAX_POINTS) d.path.push([dt, n.nx, n.ny]);
    }

    _onUp(ev) {
        if (this._isOurs(ev)) { this._stats.echo++; return; }
        if (this._skipUp) { this._skipUp = false; return; }
        const n = this._normalise(ev);
        if (!n) return;

        // An up without a matching down counts as a press at the up position.
        const now = Date.now();
        const d = this._pendingDown;
        if (!d && !this._inside(ev, n)) return;
        const held = d ? now - d.at : 0;
        const from = d || n;
        const button = typeof ev.button === 'number' ? ev.button : 0;
        const gap = this._gapBefore(d ? d.at : now);
        this._pendingDown = null;
        this._lastGestureEnd = now;

        // A flick faster than the sample interval is still a press.
        if (d && d.travelled >= Pointer.DRAG_MIN_PX && d.path.length > 1) {
            const path = d.path.slice();
            path.push([now - d.at, n.nx, n.ny]);
            // The pages it started on, like a press: the other side waits for them as well.
            const drag = {v: 5, k: 'drag', key: this.key, button: button, gap: gap, path: path};
            if (this._glass) drag.x = d.pages || this._pages(path[0][1]);
            this._emit(drag);
            return;
        }

        this._emit({
            v: 5,
            k: 'press',
            key: this.key,
            nx: from.nx,
            ny: from.ny,
            ux: n.nx,
            uy: n.ny,
            hold: held > 1500 ? 1500 : held,
            gap: gap,
            button: button,
            x: this._glass ? ((d && d.pages) || this._pages(from.nx)) : (d ? d.el : this._withLine(this._describe(ev.target), this._line ? this._line.now() : null))
        });
    }

    // Where a click was made, so the other side can still land it ---------------

    // An MFD is drawn by the aircraft: no elements, but its page is known. The lower centre screen (DU_A350_4) is
    // both MFDs, captain's on the left half, F/O's on the right: a click there carries its own half's page only.
    _pages(nx) {
        try {
            if (this._about) return this._about.page ? 'm:' + Math.round(SimVar.GetSimVarValue(this._about.page, 'number')) : '';
            if (/^DU_A380_[123]$/.test(this.key)) return '';     // A380 NDs and SD: no MFD page
            const p1 = Math.round(SimVar.GetSimVarValue('L:INI_FMC_PAGE1', 'number'));
            const p2 = Math.round(SimVar.GetSimVarValue('L:INI_FMC_PAGE2', 'number'));
            if (this.key === 'DU_A350_4' && typeof nx === 'number') return nx < 0.5 ? 'm1:' + p1 : 'm2:' + p2;
            if (this.key === 'DU_A380_4') return 'm1:' + p1;
            if (this.key === 'DU_A380_5') return 'm2:' + p2;
            return 'm:' + p1 + ',' + p2;
        } catch (e) { return ''; }
    }

    // A tablet or OIS element: its path from the screen, and the text and class of the button (or field) it
    // belongs to.
    _clickable(el) {
        const root = this._instrument;
        for (let e = el, i = 0; e && e !== root && e.nodeType === 1 && i < 8; e = e.parentElement, i++) {
            const tag = e.tagName;
            if (tag === 'BUTTON' || tag === 'A' || tag === 'INPUT' || tag === 'SELECT' || tag === 'TEXTAREA' ||
                (e.getAttribute && e.getAttribute('role')) || (e.onclick) ||
                /btn|button|toggle|tab|item|option|select|check|radio|key/i.test(e.className || '')) return e;
        }
        return el;
    }

    _text(el) {
        const t = (el.value != null && el.tagName === 'INPUT') ? (el.placeholder || el.name || '') : (el.textContent || '');
        return t.replace(/\s+/g, ' ').trim().slice(0, 40);
    }

    // An icon has no text: the label next to it (an app's name under its icon) says which.
    _label(el) {
        const root = this._instrument;
        for (let e = el, i = 0; e && e !== root && e.nodeType === 1 && i < 4; e = e.parentElement, i++) {
            const t = this._text(e);
            if (t) return t;
        }
        return '';
    }

    _cls(el) { return (typeof el.className === 'string' ? el.className : '').replace(/\s+/g, ' ').trim().slice(0, 80); }

    _describe(target) {
        try {
            const root = this._instrument;
            if (!target || target.nodeType !== 1 || !root || typeof root.contains !== 'function' || !root.contains(target)) return '';
            const el = this._clickable(target);
            const path = [];
            for (let e = el; e && e !== root && e.parentElement && path.length < 40; e = e.parentElement) {
                path.unshift(Array.prototype.indexOf.call(e.parentElement.children, e));
            }
            const s = JSON.stringify({p: path, t: this._label(el), c: this._cls(el)});
            return s.length <= 500 ? s : '';
        } catch (e) { return ''; }
    }

    // Each pilot types a line of their own (see OwnLine): this one's goes along with the click that enters it.
    useLine(line) { this._line = line; }

    // A display whose pages are kept the same (StorePages): a click says which pages were open.
    usePages(pages) { this._kept = pages; }

    _withLine(x, line) {
        const open = this._kept ? this._kept.marks() : '';
        const page = this._route ? this._route.get() : '';
        if (!line && !open && !page) return x;
        let o = {};
        try { if (x) o = JSON.parse(x); } catch (e) { /* no description */ }
        if (open) o.g = open;
        if (page) o.r = page;
        if (!line) {
            const s = JSON.stringify(o);
            return s.length <= Pointer.MAX_EXTRA ? s : x;
        }
        for (const l of [[line.text, line.data], [line.text, null]]) {
            o.l = l;
            const s = JSON.stringify(o);
            if (s.length <= Pointer.MAX_EXTRA) return s;
        }
        return JSON.stringify({l: [line.text, null]});
    }

    // ENTER puts the line into the field under the mouse: for the other side, a click there.
    pressAt(ev) {
        const n = this._normalise(ev);
        if (!n || !this._inside(ev, n)) return;
        const now = Date.now();
        const gap = this._gapBefore(now);
        this._lastGestureEnd = now;
        this._emit({v: 5, k: 'press', key: this.key, nx: n.nx, ny: n.ny, ux: n.nx, uy: n.ny, hold: 0, gap: gap, button: 0,
            x: this._withLine(this._describe(ev.target), this._line ? this._line.now() : null)});
    }

    // The element the other pilot pressed, if the point here is on something else but that element is on screen
    // with the same text and class.
    _retarget(msg, target) {
        if (this._glass || !msg.x || msg.x.charAt(0) !== '{') return null;
        let want;
        try { want = JSON.parse(msg.x); } catch (e) { return null; }
        if (!want || !want.p) return null;
        const here = target ? this._clickable(target) : null;
        if (here && this._label(here) === want.t && this._cls(here) === want.c) return null;   // already on it
        let el = this._instrument;
        for (let i = 0; i < want.p.length && el; i++) el = el.children ? el.children[want.p[i]] : null;
        if (!el || el.nodeType !== 1) return null;
        if (this._label(el) !== want.t || this._cls(el) !== want.c) return null;
        if (!want.t && !want.c) return null;   // nothing to check it by
        const b = el.getBoundingClientRect();
        if (!b.width || !b.height) return null;
        const x = Math.round(b.left + b.width / 2), y = Math.round(b.top + b.height / 2);
        const hit = this._overlay.hitTest(x, y);
        if (!hit || !(hit === el || el.contains(hit))) return null;
        this._stats.retargeted = (this._stats.retargeted || 0) + 1;
        return {target: hit, x: x, y: y};
    }

    // An MFD click waits (briefly) for this PC's MFDs to show the pages it was made on.
    _pagesMatch(msg) {
        if (!this._glass || !msg.x || msg.x.charAt(0) !== 'm') return true;
        return this._pagesOf(msg) === msg.x;
    }

    _listen(target, type, fn) {
        // Capture phase, because panel handlers may stopPropagation.
        target.addEventListener(type, fn, true);
        this._listeners.push([target, type, fn]);
    }

    /* Replay ------------------------------------------------------------------ */

    _fire(target, type, x, y, buttons, button) {
        const ev = new MouseEvent(type, {
            bubbles: true,
            cancelable: true,
            composed: true,
            view: window,
            clientX: x,
            clientY: y,
            screenX: x,
            screenY: y,
            button: button || 0,
            buttons: buttons,
            detail: 1
        });
        ev.selfEmit = true;
        return target.dispatchEvent(ev);
    }

    replay(msg) {
        if (!msg) return false;
        if (msg.key && msg.key !== this.key) return false;
        if (msg.k !== 'press' && msg.k !== 'drag') return false;
        this._more = msg.more || 0;
        this._moreAt = Date.now();
        this._queue.push(msg);
        this._pump();
        return true;
    }

    /* Re-entrant: a gesture that finishes synchronously calls back in from the loop. */
    _pump() {
        if (this._pumping) return;
        this._pumping = true;
        try {
            while (!this._busy && this._queue.length) {
                const msg = this._queue.shift();
                const wait = this._remainingGap(msg);
                if (wait > 0) {
                    // Busy during the wait, so the replaying overlay stays up.
                    this._busy = true;
                    const go = this._once(() => {
                        this._disarm();
                        this._busy = false;
                        this._runWhenReady(msg);
                        this._pump();
                    });
                    this._arm(wait + Pointer.REPLAY_DEADMAN_MS, go);
                    setTimeout(go, wait);
                    break;
                }
                this._runWhenReady(msg);
            }
        } finally {
            this._pumping = false;
        }
        this._refreshOverlay(true);
    }

    /* A live gesture already waited out its gap on the sender. A resent burst arrives
     * all at once, so it waits here. */
    _remainingGap(msg) {
        if (!this._lastReplayEnd || !msg.gap) return 0;
        const wait = msg.gap - (Date.now() - this._lastReplayEnd);
        return wait > 0 ? wait : 0;
    }

    // The same for a display whose pages are kept the same: it gets KEPT_WAIT_MS to follow by itself, then the
    // pages the click was made on are opened here. False: they are open already, or the click doesn't say.
    _otherPages(msg) {
        if (this._glass || !this._kept || !msg.x || msg.x.charAt(0) !== '{') return false;
        let open;
        try { open = JSON.parse(msg.x).g; } catch (e) { return false; }
        if (!open || this._kept.same(open)) return false;
        this._busy = true;
        const start = Date.now();
        const go = () => { msg.waited = Date.now() - start; this._busy = false; this._run(msg); this._pump(); };
        const tick = () => {
            const late = Date.now() - start >= Pointer.KEPT_WAIT_MS;
            if (!late && !this._kept.same(open)) { setTimeout(tick, 50); return; }
            const stat = late ? 'pageSet' : 'pageWaited';
            this._stats[stat] = (this._stats[stat] || 0) + 1;
            if (late) this._kept.open(open);
            setTimeout(go, Pointer.PAGE_SETTLE_MS);   // time to draw it
        };
        setTimeout(tick, 50);
        return true;
    }

    // Made on another page of the tablet: that one is opened first. False: this pilot has a page of their own open, or
    // the tablet off: the click isn't for it.
    _onRoute(msg) {
        let page = '';
        try { page = JSON.parse(msg.x).r; } catch (e) { /* it doesn't say */ }
        const here = this._route.get(), on = this._route.on();
        if (on && (typeof page !== 'string' || !page || !here || page === here)) return true;
        if (!on || Pointer.ownPage(this._private || [], here) || Pointer.ownPage(this._private || [], page)) {
            this._stats.pageSkipped = (this._stats.pageSkipped || 0) + 1;
            this._lastReplayEnd = Date.now();
            this._report(msg, 'page');
            return false;
        }
        this._route.open(page);
        return true;
    }

    // An MFD click made on another page: this MFD gets PAGE_WAIT_MS to go there by itself (the click before it may
    // just have changed the page), then it's put on that page. If it still doesn't show it, the click is skipped:
    // on another page it would press something else.
    _runWhenReady(msg) {
        if (this._route && !this._onRoute(msg)) return;
        if (this._otherPages(msg)) return;
        if (this._pagesMatch(msg)) { this._run(msg); return; }
        this._busy = true;
        const start = Date.now();
        const want = /^m([12]):(\d+)$/.exec(msg.x);
        let setAt = 0;
        const go = (skip) => {
            msg.waited = Date.now() - start;
            this._busy = false;
            if (skip) {
                this._stats.pageSkipped = (this._stats.pageSkipped || 0) + 1;
                this._lastReplayEnd = Date.now();
                this._report(msg, 'page');
            } else this._run(msg);
            this._pump();
        };
        const tick = () => {
            const now = Date.now();
            if (this._pagesMatch(msg)) {
                const stat = setAt ? 'pageSet' : 'pageWaited';
                this._stats[stat] = (this._stats[stat] || 0) + 1;
                // The new page needs a moment to be drawn before it takes a click.
                setTimeout(() => go(!this._pagesMatch(msg) && !!want), Pointer.PAGE_SETTLE_MS);
                return;
            }
            if (!setAt && now - start >= Pointer.PAGE_WAIT_MS) {
                // A key: with the page put back its field would no longer be selected, so it isn't typed.
                if (Pointer.isKey(msg)) { go(true); return; }
                if (!want) { this._stats.pageLate = (this._stats.pageLate || 0) + 1; go(false); return; }
                setAt = now;
                try { SimVar.SetSimVarValue('L:INI_FMC_PAGE' + want[1], 'number', Number(want[2])); }
                catch (e) { /* skipped below when it does not change */ }
            } else if (setAt && now - setAt >= Pointer.PAGE_SET_MS) { go(true); return; }
            setTimeout(tick, 100);
        };
        setTimeout(tick, 100);
    }

    _run(msg) {
        this._busy = true;
        this._result = 'ok';
        for (let i = 0; i < this._replayFns.length; i++) {
            try { this._replayFns[i](msg); } catch (e) { /* a bad consumer must not break replay */ }
        }
        const done = this._once(() => {
            this._disarm();
            this._busy = false;
            this._lastReplayEnd = Date.now();
            this._report(msg, this._result);
            this._pump();
        });
        const expect = Pointer.isKey(msg) ? this._replayKey(msg, done)
            : Pointer.isText(msg) ? this._replayText(msg, done)
            : msg.k === 'drag' ? this._replayDrag(msg, done) : this._replayPress(msg, done);
        if (expect < 0 && this._result === 'ok') this._result = 'missed';
        if (expect < 0) { done(); return; }   // nothing to hit: nothing to wait for
        if (!this._busy) return;              // finished synchronously
        this._arm(expect + Pointer.REPLAY_DEADMAN_MS, done);
        this._refreshOverlay(true);
    }

    /* Releases the queue if a gesture's timers never finish. */
    _arm(ms, release) {
        this._disarm();
        this._deadman = setTimeout(() => {
            this._deadman = null;
            console.warn('[FsCopilot] [Pointer] Replay did not complete - releasing the queue');
            this._stats.stalled++;
            this._result = 'stalled';
            release();
        }, ms);
    }

    _disarm() {
        if (!this._deadman) return;
        clearTimeout(this._deadman);
        this._deadman = null;
    }

    _once(fn) {
        let ran = false;
        return () => {
            if (ran) return;
            ran = true;
            fn();
        };
    }

    /* Returns the gesture's duration, or -1 if nothing was under the point. */
    _replayPress(msg, done) {
        const r = this._rect();
        if (!r.width || !r.height) { this._stats.missed++; return -1; }

        let x = Math.round(r.left + msg.nx * r.width);
        let y = Math.round(r.top + msg.ny * r.height);
        const ux = msg.ux == null ? msg.nx : msg.ux;
        const uy = msg.uy == null ? msg.ny : msg.uy;

        let target = this._overlay.hitTest(x, y);
        let x2 = Math.round(r.left + ux * r.width);
        let y2 = Math.round(r.top + uy * r.height);
        const moved = this._retarget(msg, target);
        if (moved) { target = moved.target; x = moved.x; y = moved.y; x2 = moved.x; y2 = moved.y; }
        if (!target) { this._stats.missed++; return -1; }

        if (this._glass) return this._replayGlassPress(msg, target, x, y, x2, y2, done);

        const line = this._line ? this._line.of(msg) : null;
        const finish = () => {
            const upTarget = this._overlay.hitTest(x2, y2) || target;
            if (line) this._line.clicking(true);
            this._fire(upTarget, 'mouseup', x2, y2, 0, msg.button);
            this._fire(upTarget, 'click', x2, y2, 0, msg.button);
            if (line) { this._line.clicking(false); this._line.putBack(); }
            this._follow(upTarget);
            this._stats.replayed++;
            done();
        };

        // The hold duration is kept, because panels read it (hold-to-reset and similar).
        const hold = msg.hold && msg.hold > 40 ? msg.hold : 0;
        this._fire(target, 'mousedown', x, y, 1, msg.button);
        if (!line) {
            if (hold) setTimeout(finish, hold); else finish();
            return hold;
        }
        // The field takes the line as the page last drew it, so it's shown a moment before the release.
        const wait = Math.max(0, hold - Pointer.LINE_MS);
        const enter = () => { this._line.show(line, x2, y2); setTimeout(finish, Pointer.LINE_MS); };
        if (wait) setTimeout(enter, wait); else enter();
        return wait + Pointer.LINE_MS;
    }

    // The A380 takes a click where it's told, but the simulator passes input only to the display the mouse is on.
    // So the display is told that a mouse entered, and that it left again, unless this PC's own mouse is on it.
    _needsEnter() { return this._about ? this._about.hover !== false : /^DU_A380_/.test(this.key); }

    _canvas(el) {
        for (let e = el, i = 0; e && e.nodeType === 1 && i < 8; e = e.parentElement, i++) {
            if (/^wasm-sim-canvas$/i.test(e.tagName)) return e;
        }
        return el;
    }

    _enter(target, x, y) {
        if (!this._needsEnter()) return;
        this._fire(target, 'mouseover', x, y, 0, 0);
        this._edge(target, 'mouseenter', x, y);
    }

    _leave(target, x, y) {
        if (this._needsEnter() && !this._hover) this._edge(target, 'mouseleave', x, y);
    }

    // Enter and leave don't bubble, so they go straight to the element that listens for them.
    _edge(target, type, x, y) {
        const ev = new MouseEvent(type, {bubbles: false, cancelable: false, view: window, clientX: x, clientY: y});
        ev.selfEmit = true;
        this._canvas(target).dispatchEvent(ev);
    }

    // Hover, press, release, settle: each step gets its own sim frames, or the display can merge a fast burst into
    // fewer clicks.
    _replayGlassPress(msg, target, x, y, x2, y2, done) {
        const hold = Math.max(msg.hold || 0, Pointer.GLASS_HOLD_MS);
        this._enter(target, x, y);
        this._fire(target, 'mousemove', x, y, 0, 0);
        setTimeout(() => {
            this._fire(target, 'mousedown', x, y, 1, msg.button);
            setTimeout(() => {
                const up = this._overlay.hitTest(x2, y2) || target;
                if (x2 !== x || y2 !== y) this._fire(up, 'mousemove', x2, y2, 1, 0);
                this._fire(up, 'mouseup', x2, y2, 0, msg.button);
                this._fire(up, 'click', x2, y2, 0, msg.button);
                this._stats.replayed++;
                setTimeout(() => { this._leave(target, x2, y2); done(); }, Pointer.GLASS_STEP_MS);
            }, hold);
        }, Pointer.GLASS_STEP_MS);
        return hold + 2 * Pointer.GLASS_STEP_MS;
    }

    /* No click at the end: a pan that ends on another element must not also select it. */
    _replayDrag(msg, done) {
        const pts = msg.path;
        if (!pts || pts.length < 2) { this._stats.missed++; return -1; }

        const r = this._rect();
        if (!r.width || !r.height) { this._stats.missed++; return -1; }

        const px = (i) => ({
            x: Math.round(r.left + pts[i][1] * r.width),
            y: Math.round(r.top + pts[i][2] * r.height)
        });

        const first = px(0);
        const start = this._overlay.hitTest(first.x, first.y);
        if (!start) { this._stats.missed++; return -1; }

        if (this._glass) this._enter(start, first.x, first.y);
        if (this._glass) this._fire(start, 'mousemove', first.x, first.y, 0, 0);
        this._fire(start, 'mousedown', first.x, first.y, 1, msg.button);

        // Scheduled from the gesture start rather than chained, so timer delays don't add up.
        let elapsed = 0;
        let prev = 0;
        for (let i = 1; i < pts.length; i++) {
            let step = pts[i][0] - prev;
            if (step < 0) step = 0;
            if (step > Pointer.DRAG_MAX_STEP_MS) step = Pointer.DRAG_MAX_STEP_MS;
            prev = pts[i][0];
            elapsed += step;

            ((index, when, isLast) => {
                setTimeout(() => {
                    const p = px(index);
                    const target = this._overlay.hitTest(p.x, p.y) || start;
                    if (isLast) {
                        this._fire(target, 'mouseup', p.x, p.y, 0, msg.button);
                        // A Wasm display is one element, so the browser always clicked here too.
                        if (this._glass) this._fire(target, 'click', p.x, p.y, 0, msg.button);
                        this._stats.replayed++;
                        if (this._glass) setTimeout(() => { this._leave(start, p.x, p.y); done(); }, Pointer.GLASS_STEP_MS);
                        else done();
                    } else {
                        this._fire(target, 'mousemove', p.x, p.y, 1, msg.button);
                    }
                }, when);
            })(i, elapsed, i === pts.length - 1);
        }

        return elapsed;
    }
}

/* Pixel thresholds, not rect fractions, so they mean the same on every panel size. */
Pointer.DRAG_MIN_PX = 4;        // below this the gesture was a press
Pointer.DRAG_SAMPLE_MS = 33;    // ~30 Hz
Pointer.DRAG_MIN_STEP_PX = 2;   // ignore jitter between samples
Pointer.DRAG_MAX_POINTS = 240;  // bounds the message; ~8s of dragging
Pointer.DRAG_MAX_STEP_MS = 250; // a mid-drag pause replays as a bounded pause
Pointer.EDGE_TOLERANCE = 0.02;  // rect fraction allowed outside [0,1] when only the point can be tested
Pointer.GAP_MAX_MS = 1000;      // idle time between gestures is preserved up to this
Pointer.MAX_EXTRA = 1000;       // the app passes 1024 on
Pointer.LINE_MS = 80;
Pointer.REPLAY_DEADMAN_MS = 3000; // past a gesture's expected end, release the queue
// One gesture fits underneath: a full drag replays in ~8 s, and one that stalls is released
// by the deadman around 11. Past this the block is a backlog, which nothing bounds.
Pointer.REPLAY_NOTICE_MS = 12000;
Pointer.KEY_BUTTON = 240;       // marks a typed key, see captureKey
Pointer.TEXT_BUTTON = 243;      // marks a key typed into a tablet field, see captureText
Pointer.TEXT_STEP_MS = 30;
// Same order as App.Keys in A350Keys: both are the wire format.
Pointer.KEY_NAMES = ('0 1 2 3 4 5 6 7 8 9 A B C D E F G H I J K L M N O P Q R S T U V W X Y Z ' +
    'SPACE BACKSPACE CLR ENTER ESC UP DOWN LEFT RIGHT PLUS MINUS SLASH DECIMAL').split(' ');
Pointer.KEY_CHARS = {SPACE: ' ', PLUS: '+', MINUS: '-', SLASH: '/', DECIMAL: '.'};
Pointer.PAGE_WAIT_MS = 1000;    // an MFD gets this long to reach the click's page by itself
Pointer.PAGE_SET_MS = 1500;     // and this long to show it once it was set
Pointer.KEPT_WAIT_MS = 600;     // a display that keeps its pages the same gets this long to follow
Pointer.PAGE_SETTLE_MS = 300;   // the page is there: time to draw it
Pointer.PAGE_NEW_MS = 150;      // a key typed this soon after a page change was typed before it
Pointer.FIRST_PAGE_KEY = 49;    // A350Keys numbers from here on open a page (ATC, INIT, FPLN...)
Pointer.MORE_MAX_MS = 12000;    // an app that says more is coming is believed this long
Pointer.GLASS_STEP_MS = 50;     // hover before a press, and rest after a release
Pointer.GLASS_HOLD_MS = 60;     // shortest press a Wasm display is given
Pointer.STATE_DEADMAN_MS = 8000;
Pointer.OWN_MOUSE_MS = 1500;     // follow: this pilot's own mouse keeps the cursor this long after it moved
Pointer.BLOCK_MAX_MS = 15000;    // longest a connecting/degraded lock may hold a screen
Pointer.LOST_LINGER_MS = 10000;  // how long the red warning stands before retracting itself

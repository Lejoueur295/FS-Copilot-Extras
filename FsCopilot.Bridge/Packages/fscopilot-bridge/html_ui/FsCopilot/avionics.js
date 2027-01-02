/*
 * Keeps displays the same on both PCs by comparing them. Clicks and keys are shared as they happen, about a
 * second after the last one, both PCs tell each other what their displays show, and what differs is taken from
 * the pilot who touched the displays last (FS Copilot says who: "mine"). So a lost click, a click that arrived
 * on another page, or a pilot who joins later can't leave them different.
 *
 * What is compared is written in the aircraft's Extras file:
 *  - tabs: groups of buttons of which one is lit, the other one is clicked where it differs.
 *  - avionics: displays made with the simulator's own avionics framework (Garmin and Honeywell displays of
 *    many aircraft) tell each other everything over one bus. Their settings, the values they passed on, and
 *    their flight plans are read there and put there, whatever page is open.
 *
 * Coherent GT is Chrome 49: no optional chaining, no ??, no class fields.
 */
class AvionicsBus {
    constructor(onEvent) {
        this._id = Math.floor(Math.random() * 1e15);
        this._last = -1;
        this._ready = false;
        const take = (data) => {
            // Every package arrives twice.
            if (!data || data.busId === this._id || data.packagedId === this._last || !Array.isArray(data.data)) return;
            this._last = data.packagedId;
            data.data.forEach((e) => { try { onEvent(e.topic, e.data); } catch (x) { console.warn('[FsCopilot] [Avionics] ' + e.topic + ': ' + x); } });
        };
        this._take = take;
        this._listener = RegisterGenericDataListener(() => {
            this._listener.onDataReceived(AvionicsBus.KEY, take);
            this._ready = true;
        });
        // What the display of this very page says and hears (VCockpit.js).
        this._here = window.fscGeneric;
        if (this._here) this._here.said = (key, data) => { if (key === AvionicsBus.KEY) take(JSON.parse(JSON.stringify(data))); };
    }

    get ready() { return this._ready; }

    // All of one call arrive together, before the displays draw again. events: [topic, data, kept for displays
    // that start later]
    send(events) {
        if (!this._ready || !events.length) return;
        const text = JSON.stringify({
            busId: this._id, packagedId: Math.floor(Math.random() * 1e9),
            data: events.map((e) => ({topic: e[0], data: e[1], isCached: !!e[2]}))
        });
        this._listener.send(AvionicsBus.KEY, JSON.parse(text));
        if (!this._here) return;
        (this._here.heard[AvionicsBus.KEY] || []).forEach((hear) => {
            if (hear !== this._take) try { hear(JSON.parse(text)); } catch (x) { console.warn('[FsCopilot] [Avionics] ' + x); }
        });
    }
}
AvionicsBus.KEY = 'wt.eb.evt';

// Flight plans of the avionics framework: a short text to compare them by, and the steps that make one like
// another.
class PlanText {
    static of(plan) {
        if (!plan) return null;
        const d = plan._procedureDetails || {};
        const legs = [];
        (plan.planSegments || []).forEach((s, i) => {
            if (!s) return;
            legs.push('S' + i + s.segmentType + (s.airway || ''));
            (s.legs || []).forEach((l) => legs.push(PlanText.leg(l)));
        });
        return PlanText.hash([PlanText.airport(plan, 'origin'), PlanText.airport(plan, 'destination'), PlanText.sorted(d)].concat(legs).join('\n'));
    }

    // Its name in the plan as the bus carries it, or as older versions of the framework have it.
    static airport(plan, which) { return plan['_' + which + 'Airport'] || plan[which + 'Airport'] || ''; }

    static leg(l) {
        const g = l.leg || {}, v = l.verticalData || {};
        const n = (x, by) => typeof x === 'number' ? Math.round(x * by) / by : x === undefined || x === null ? '' : x;
        return [g.type, g.fixIcao, g.turnDirection, g.flyOver, g.altDesc, n(g.altitude1, 1), n(g.altitude2, 1), n(g.speedRestriction, 1), n(g.lat, 20), n(g.lon, 20),
            (l.flags || 0), v.altDesc, n(v.altitude1, 1), n(v.altitude2, 1), n(v.speed, 100), v.speedDesc, n(v.fpa, 10)].join(',');
    }

    static sorted(o) {
        if (Array.isArray(o)) return '[' + o.map(PlanText.sorted).join(',') + ']';
        if (!o || typeof o !== 'object') return JSON.stringify(o === undefined ? null : o);
        return '{' + Object.keys(o).sort().map((k) => k + ':' + PlanText.sorted(o[k])).join(',') + '}';
    }

    // What the aircraft keeps working out by itself doesn't count as a change.
    static without(x, names) {
        if (!names.length) return x;
        let o = x;
        if (typeof x === 'string') { try { o = JSON.parse(x); } catch (e) { return x; } }
        if (!o || typeof o !== 'object') return x;
        const out = {};
        Object.keys(o).forEach((k) => { if (names.indexOf(k) < 0) out[k] = o[k]; });
        return out;
    }

    static hash(text) {
        let a = 5381, b = 52711;
        for (let i = 0; i < text.length; i++) { const c = text.charCodeAt(i); a = (a * 33 ^ c) | 0; b = (b * 31 + c) | 0; }
        return text.length + '.' + (a >>> 0).toString(36) + (b >>> 0).toString(36);
    }

    static active(plan) {
        const t = plan._directToData || {};
        return [plan._activeLateralLegIndex, t.segmentIndex, t.segmentLegIndex].join(',');
    }

    // Only what has to travel: the calculated paths are made again by the other PC.
    static pack(plan) {
        return {
            origin: PlanText.airport(plan, 'origin'), originIcao: plan._originAirportIcao,
            dest: PlanText.airport(plan, 'destination'), destIcao: plan._destinationAirportIcao,
            details: plan._procedureDetails, user: plan.userData, direct: plan._directToData,
            active: [plan._activeLateralLegIndex, plan._activeVerticalLegIndex, plan._activeCalculatingLegIndex],
            segments: (plan.planSegments || []).map((s) => !s ? null : {
                type: s.segmentType, airway: s.airway,
                legs: (s.legs || []).map((l) => ({leg: l.leg, flags: l.flags, vertical: l.verticalData, user: l.userData}))
            })
        };
    }

    // The changes that turn this PC's plan into the other pilot's, as the displays themselves would tell each
    // other.
    static steps(index, mine, p, suffix) {
        const out = [];
        const add = (name, data) => out.push(['fplsync_fpl' + name + suffix, Object.assign({planIndex: index}, data), false]);
        (mine.planSegments || []).map((s, i) => s ? i : -1).filter((i) => i >= 0).reverse()
            .forEach((i) => add('SegmentChange', {segmentIndex: i, type: 'Removed'}));
        add('OriginDestChanged', p.origin ? {type: 'OriginAdded', airport: p.origin, airportIcao: p.originIcao} : {type: 'OriginRemoved'});
        add('OriginDestChanged', p.dest ? {type: 'DestinationAdded', airport: p.dest, airportIcao: p.destIcao} : {type: 'DestinationRemoved'});
        p.segments.forEach((s, i) => {
            if (!s) return;
            add('SegmentChange', {segmentIndex: i, type: 'Added', segment: {segmentType: s.type, airway: s.airway}});
            s.legs.forEach((l, k) => {
                const leg = {leg: l.leg, flags: l.flags, verticalData: l.vertical};
                add('LegChange', {segmentIndex: i, legIndex: k, type: 'Added', leg: leg});
                add('LegChange', {segmentIndex: i, legIndex: k, type: 'Changed', leg: leg});
                Object.keys(l.user || {}).forEach((key) => add('LegUserDataSet', {segmentIndex: i, legIndex: k, key: key, data: l.user[key]}));
            });
        });
        add('ProcDetailsChanged', {details: p.details});
        Object.keys(mine.userData || {}).filter((k) => !p.user || !(k in p.user)).forEach((k) => add('UserDataDelete', {key: k}));
        Object.keys(p.user || {}).forEach((k) => add('UserDataSet', {key: k, data: p.user[k]}));
        PlanText.legs(index, p, add);
        add('CalculatePended', {index: 0});
        return out;
    }

    static legs(index, p, add) {
        const at = (n) => {
            for (let i = 0, o = 0; i < p.segments.length; i++) {
                const c = p.segments[i] ? p.segments[i].legs.length : 0;
                if (n < o + c) return [i, n - o];
                o += c;
            }
            return [-1, -1];
        };
        add('DirectToDataChanged', {directToData: p.direct || {segmentIndex: -1, segmentLegIndex: -1}});
        ['Calculating', 'Lateral', 'Vertical'].forEach((type) => {
            const n = p.active[type === 'Lateral' ? 0 : type === 'Vertical' ? 1 : 2] || 0, w = at(n);
            add('ActiveLegChange', {index: n, segmentIndex: w[0], legIndex: w[1], previousSegmentIndex: -1, previousLegIndex: -1, type: type});
        });
    }
}

class SameDisplays {
    /*
     * setup: {tabs: [{buttons, on}], avionics: null or {settings, own, values: [{topic, by, value, ignore}], plans, editing, performance}}
     * tell(message) sends one to the other PC, through FS Copilot. touched(): this pilot did something here without a click.
     */
    constructor(setup, tell, touched) {
        this._setup = setup;
        this._send = tell;
        this._now = {};          // name -> value as text
        this._heard = {};        // the message a passed-on value came in, to be able to say it again
        this._plans = {};
        this._changed = 0;
        this._sentAt = 0;
        this._askedAt = 0;
        this._apart = {};        // name -> since when it differs
        this._repairs = {};
        this._tries = {};
        this._mine = true;
        this._sync = 'none';
        this._dirty = true;
        this._uid = Math.floor(Math.random() * 1e9) + 1;
        const a = setup.avionics;
        if (a) {
            this._names = {};
            a.settings.forEach((n) => { this._names[n] = true; });
            this._bus = new AvionicsBus((topic, data) => this._event(topic, data));
            if (a.plans.length && touched) this._routesFromTablet(touched);
        }
        this._timer = setInterval(() => { try { this._look(); } catch (e) { console.warn('[FsCopilot] [Displays] ' + e); } }, SameDisplays.LOOK_MS);
        console.log('[FsCopilot] [Displays] ' + setup.tabs.length + ' group(s) of tabs' + (a ? ', ' + a.settings.length + ' setting(s), plans ' + a.plans.join(' ') : ''));
    }

    stop() { clearInterval(this._timer); this._stopped = true; if (this._route) this._route.destroy(); }

    // A route the pilot sends from the simulator's own tablet (SimBrief, Navigraph, the planner) to the displays.
    _routesFromTablet(touched) {
        const sdk = window.msfssdk, routes = sdk && sdk.FlightPlanRouteManager;
        if (!routes || !routes.getManager) return;
        routes.getManager().then((m) => {
            if (this._stopped) return;
            this._routes = m;
            this._route = m.syncedAvionicsRoute.sub((route) => {
                if (!route) return;
                // The other pilot's, put in from here a moment ago.
                if (Date.now() - (this._routeAt || 0) < SameDisplays.ROUTE_MS) { this._routeAt = 0; return; }
                console.log('[FsCopilot] [Displays] Route from the tablet');
                touched();
                // It waits to be activated, and the comparison only sees a waiting plan where both have one.
                if (this._sync === 'live') this._send({route: route});
            }, false);
        }).catch((e) => console.warn('[FsCopilot] [Displays] No routes from the tablet: ' + e));
    }

    // mine: this pilot was the last to touch the displays.
    state(sync, mine) {
        const was = this._sync;
        this._sync = sync;
        this._mine = mine;
        this._stateAt = Date.now();
        if (sync === 'live' && was !== 'live') { this._sentAt = 0; this._askedAt = 0; this._apart = {}; this._repairs = {}; this._tries = {}; this._peer = null; this._dirty = true; }
        if (sync === 'none' && was !== 'none') this._ownBack();
    }

    _event(topic, data) {
        if (this._stopped) return;
        const a = this._setup.avionics;
        if (topic.indexOf('usersetting_sync_cross_') === 0) {
            const name = topic.substring(23);
            if (!this._names[name] || !data) return;
            this._note('s:' + name, JSON.stringify(data.value === undefined ? null : data.value), data.initUid === this._uid);
            return;
        }
        if (topic.indexOf('fplsync_') === 0) {
            if (topic === 'fplsync_fplResponse' + a.suffix) { if (data && data.uid === this._uid && this._planAsked) { this._planAsked = false; this._takePlans(data.flightPlans || []); } }
            else if (topic.indexOf('Request') < 0 && topic.indexOf('Response') < 0) { this._dirty = true; if (!/Calculat|Batch/.test(topic)) this._planAt = Date.now(); }
            return;
        }
        a.values.forEach((v) => {
            if (v.topic !== topic) return;
            const by = v.by.map((k) => data && data[k]).join('|');
            const name = 'v:' + topic + '|' + by;
            this._heard[name] = {topic: topic, data: data};
            const x = PlanText.without(v.value ? data && data[v.value] : data, v.ignore || []);
            this._note(name, PlanText.sorted(x === undefined ? null : x), false);
        });
    }

    // quiet: an answer to our own question, no sign of anybody doing something.
    _note(name, value, quiet) {
        if (this._now[name] === value) return;
        const known = this._now[name] !== undefined;
        if (known && this._sync === 'live' && name.charAt(0) === 's') { if (this._mine) this._chosen(name); else this._keepOwn([name]); }
        this._now[name] = value;
        if (!quiet || known) this._changed = Date.now();
    }

    _takePlans(plans) {
        const a = this._setup.avionics;
        a.plans.concat(a.editing && this._editing ? [a.editing.plan] : []).forEach((i) => {
            const p = plans[i];
            this._plans[i] = p || null;
            this._note('f:' + i, p ? PlanText.of(p) : 'none', true);
            if (p) this._note('a:' + i, PlanText.active(p), true);
        });
        if (a.editing && !this._editing) { delete this._now['f:' + a.editing.plan]; delete this._now['a:' + a.editing.plan]; }
    }

    _ask(now) {
        const a = this._setup.avionics;
        if (!a || !this._bus.ready) return;
        if (a.editing) this._editing = SimVar.GetSimVarValue(a.editing.while, 'number') > 0;
        const out = [];
        if (now - this._askedAt > SameDisplays.ASK_MS) {
            this._askedAt = now;
            this._dirty = true;
            // The question the displays ask each other when they start, not kept, so nobody takes its empty value.
            a.settings.forEach((n) => out.push(['usersetting_init_cross_' + n, {value: null, syncTime: 0, uid: this._uid}, false]));
        }
        if (this._dirty && a.plans.length && now - (this._planAskAt || 0) > 1000) {
            this._dirty = false;
            this._planAskAt = now;
            this._planAsked = true;
            out.push(['fplsync_fplRequest' + a.suffix, {uid: this._uid}, false]);
        }
        this._bus.send(out);
    }

    _groups() {
        const out = [];
        this._setup.tabs.forEach((t, n) => {
            if (t.router) return;
            const parents = [];
            const all = document.querySelectorAll(t.buttons);
            for (let i = 0; i < all.length; i++) {
                const el = all[i];
                if (!el.offsetWidth && !el.getBoundingClientRect().width) continue;
                let at = parents.indexOf(el.parentElement);
                if (at < 0) { at = parents.length; parents.push(el.parentElement); out.push({name: 't:' + n + ':' + at, on: t.on, buttons: []}); }
                out[out.length - parents.length + at].buttons.push(el);
            }
        });
        return out;
    }

    _tabs() {
        const seen = {};
        this._groups().forEach((g) => {
            const lit = g.buttons.map((b, i) => b.classList.contains(g.on) ? i : -1).filter((i) => i >= 0);
            if (lit.length !== 1) return;
            seen[g.name] = true;
            this._note(g.name, g.buttons.length + '/' + lit[0], false);
        });
        this._setup.tabs.forEach((t, n) => {
            if (t.router === 'react') {
                const page = ReactRoute.get();
                if (!page || !ReactRoute.on() || Pointer.ownPage(this._setup.own || [], page)) return;
                seen['t:' + n + ':page'] = true;
                this._note('t:' + n + ':page', page, false);
                return;
            }
            const r = t.router && this._router(t.router);
            // A page opened with something of its own (one waypoint, one message) can't be opened from here.
            if (!r || Object.keys(r.params || {}).length) return;
            seen['t:' + n + ':page'] = true;
            this._note('t:' + n + ':page', r.activeRouteSubject.get() + ' ' + r.currentSubpageIndex.get(), false);
        });
        Object.keys(this._now).forEach((k) => { if (k.indexOf('t:') === 0 && !seen[k]) delete this._now[k]; });
    }

    // An FMC of the avionics framework (Working Title's Collins ones) has its pages in a router. way: from its
    // element to it.
    _router(way) {
        if (this._pages) return this._pages;
        const all = document.querySelectorAll('*'), steps = way.split('.');
        for (let i = 0; i < all.length; i++) {
            let at = all[i];
            for (let k = 0; at && k < steps.length; k++) at = at[steps[k]];
            if (at && at.activeRouteSubject && at.currentSubpageIndex && typeof at.navigateTo === 'function') return this._pages = at;
        }
        return null;
    }

    _openPage(router, their) {
        const to = their.split(' '), sub = Number(to[1]);
        if (!router || !router.routes || !(to[0] in router.routes)) return;
        if (router.activeRouteSubject.get() !== to[0]) router.navigateTo(to[0]);
        // How many parts the page has is known once it's drawn.
        setTimeout(() => {
            if (router.activeRouteSubject.get() === to[0] && sub >= 1 && sub <= router.currentSubpageCount.get()) router.currentSubpageIndex.set(sub);
        }, SameDisplays.PAGE_DRAWN_MS);
    }

    _look() {
        const now = Date.now();
        // FS Copilot is gone, or was never there.
        if (now - (this._stateAt || 0) > 30000 && !(window.fscChannel && window.fscChannel.state() === 'open')) { if (this._sync !== 'none') this.state('none', true); }
        if (this._sync !== 'live') {
            if (!this._checked && now - (this._born || (this._born = now)) > 30000) { this._checked = true; this._ownBack(); }
            return;
        }
        this._ask(now);
        this._tabs();
        const quiet = now - this._changed > SameDisplays.QUIET_MS;
        if (quiet && this._names && now - this._askedAt < 1500 && !this._sentAt) return;   // the first answers are still coming in
        if (quiet && (this._changed > this._sentAt || this._again || now - this._sentAt > SameDisplays.BEAT_MS)) {
            this._sentAt = now;
            this._again = false;
            this._send({d: this._told()});
        }
        if (this._peer && quiet && this._changed < this._peer.at) this._compare(now);
    }

    // What this PC has, with a passed-on value goes the message it came in, for a PC that never got it.
    _told() {
        const out = Object.assign({}, this._now);
        Object.keys(this._heard).forEach((n) => { out['>' + n] = JSON.stringify(this._heard[n].data); });
        return out;
    }

    // From the other PC. mine: this pilot touched the displays last.
    take(msg) {
        if (this._sync !== 'live') return;
        if (msg.d && typeof msg.d === 'object') { this._peer = {d: msg.d, mine: msg.mine === true, at: Date.now()}; }
        if (msg.plan && msg.mine !== true) this._putPlan(msg.plan);
        if (msg.route && this._routes) this._putRoute(msg.route);
    }

    _compare(now) {
        const theirs = this._peer.d, a = this._setup.avionics, apart = {};
        const steps = [], done = [];
        let click = null;
        Object.keys(theirs).forEach((name) => {
            const their = theirs[name], mine = this._now[name];
            const kind = name.charAt(0);
            if (typeof their !== 'string' || kind === '>') return;
            if (their === mine) {
                // The same again: a later difference starts afresh.
                delete this._repairs[name];
                if (this._tries[name] && now - this._tries[name].at > 10000) delete this._tries[name];
                return;
            }
            if (mine === undefined && kind !== 'v') return;
            const never = mine === undefined;               // passed on by the displays, and it never came here
            const since = apart[name] = this._apart[name] || now;
            const wait = kind === 'f' ? SameDisplays.PLAN_MS : kind === 'a' ? SameDisplays.LEG_MS : SameDisplays.QUIET_MS;
            if (now - since < wait) return;
            if ((never || !this._peer.mine) && kind !== 'f') {
                // Something this aircraft won't take must not be tried for ever.
                const t = this._tries[name] || (this._tries[name] = {pair: '', count: 0});
                if (t.pair !== mine + '<' + their) { t.pair = mine + '<' + their; t.count = 0; }
                if (++t.count > 5) return;
                t.at = now;
            }
            if (this._peer.mine && !never) {
                // The other PC takes it from here. For a plan it needs the whole plan.
                if (kind === 'f') this._sendPlan(name, their, now); else this._again = this._again || now - this._sentAt > 3000;
                return;
            }
            if (!a && kind !== 't') return;
            if (kind === 's' && this._names[name.substring(2)]) { steps.push(this._setting(name.substring(2), JSON.parse(their))); done.push(name); }
            else if (kind === 'v') this._say(name, their, steps, done);
            else if (kind === 't' && !click) click = [name, their];
            else if (kind === 'a' && theirs['f' + name.substring(1)] === this._now['f' + name.substring(1)]) { this._leg(Number(name.substring(2)), their, steps); done.push(name); }
        });
        this._apart = apart;
        if (steps.length) {
            this._keepOwn(done);
            this._bus.send(steps);
            done.forEach((n) => { this._now[n] = theirs[n]; });    // our own messages don't come back to us
        }
        if (click) this._click(click[0], click[1]);
        done.concat(click ? [click[0]] : []).forEach((n) => { delete this._apart[n]; });
        if (done.length || click) this._again = true;              // so the other PC knows
        if (done.length || click) console.log('[FsCopilot] [Displays] Made the same: ' + done.concat(click ? [click[0]] : []).join(', '));
    }

    _setting(name, value) { return ['usersetting_sync_cross_' + name, {value: value, syncTime: Date.now()}, true]; }

    _say(name, their, steps, done) {
        const v = this._setup.avionics.values.filter((x) => name.indexOf('v:' + x.topic + '|') === 0)[0];
        const say = this._peer.d['>' + name];
        if (!v || !say) return;
        steps.push([v.topic, JSON.parse(say), true]);
        this._heard[name] = {topic: v.topic, data: JSON.parse(say)};
        this._now[name] = their;
        done.push(name);
    }

    _leg(i, their, steps) {
        const n = their.split(',').map(Number), p = this._plans[i];
        if (!p || n.some(isNaN)) return;
        const pack = PlanText.pack(p);
        pack.active = [n[0], Math.max(n[0], p._activeVerticalLegIndex), p._activeCalculatingLegIndex];
        pack.direct = {segmentIndex: n[1], segmentLegIndex: n[2]};
        const suffix = this._setup.avionics.suffix;
        PlanText.legs(i, pack, (name, data) => steps.push(['fplsync_fpl' + name + suffix, Object.assign({planIndex: i}, data), false]));
        steps.push(['fplsync_fplCalculatePended' + suffix, {planIndex: i, index: 0}, false]);
        this._dirty = true;
    }

    _click(name, their) {
        if (/:page$/.test(name)) { const t = this._setup.tabs[Number(name.split(':')[1])]; if (t && t.router === 'react') ReactRoute.open(their); else if (t && t.router) this._openPage(this._router(t.router), their); return; }
        const g = this._groups().filter((x) => x.name === name)[0], p = their.split('/').map(Number);
        if (!g || g.buttons.length !== p[0] || !g.buttons[p[1]]) return;
        const el = g.buttons[p[1]], r = el.getBoundingClientRect();
        ['mousedown', 'mouseup', 'click'].forEach((type) => {
            const ev = new MouseEvent(type, {bubbles: true, cancelable: true, view: window, clientX: r.left + r.width / 2, clientY: r.top + r.height / 2, button: 0, buttons: type === 'mousedown' ? 1 : 0});
            ev.selfEmit = true;
            el.dispatchEvent(ev);
        });
    }

    // At most three times for the same two plans, or two PCs with different navigation data would go on for ever.
    _sendPlan(name, their, now) {
        const i = Number(name.substring(2)), pair = this._now[name] + '<' + their;
        const r = this._repairs[name] || (this._repairs[name] = {pair: '', count: 0, at: 0});
        if (r.pair !== pair) { r.pair = pair; r.count = 0; }
        if (!this._plans[i] || r.count >= 3 || now - r.at < 15000) return;
        r.count++;
        r.at = now;
        this._send({plan: {i: i, f: this._now[name], p: PlanText.pack(this._plans[i])}});
    }

    // A route the other pilot sent from the tablet: this aircraft loads it as if it came from its own.
    _putRoute(route) {
        this._routeAt = Date.now();
        this._routes.sendRouteToAvionics(route).catch((e) => console.warn('[FsCopilot] [Displays] Route of the other pilot: ' + e));
        console.log('[FsCopilot] [Displays] Route from the other pilot\'s tablet');
    }

    _putPlan(msg) {
        const a = this._setup.avionics;
        if (!a || !this._plans[msg.i] || !msg.p || !Array.isArray(msg.p.segments) || msg.f === this._now['f:' + msg.i]) return;
        if (Date.now() - (this._planAt || 0) < 2000) return;    // it's being changed here right now
        this._bus.send(PlanText.steps(msg.i, this._plans[msg.i], msg.p, a.suffix));
        this._dirty = true;
        console.log('[FsCopilot] [Displays] Flight plan ' + msg.i + ' made the same');
    }

    // Options the aircraft saves for this pilot: kept before the other pilot's go in, put back when the session
    // ends.
    _keepOwn(names) {
        const own = this._setup.avionics.own;
        const kept = SameDisplays._kept();
        let n = 0;
        names.forEach((name) => {
            const s = name.substring(2);
            if (name.charAt(0) !== 's' || own.indexOf(s) < 0 || s in kept) return;
            kept[s] = this._now[name];
            n++;
        });
        if (!n) return;
        kept[SameDisplays.WHERE] = this._setup.avionics.screen;
        SameDisplays._keep(kept);
    }

    // Changed by this pilot during the session: that is the own choice now.
    _chosen(name) {
        const kept = SameDisplays._kept(), s = name.substring(2);
        if (!(s in kept)) return;
        delete kept[s];
        SameDisplays._keep(kept);
    }

    _ownBack() {
        const a = this._setup.avionics;
        if (!a || !this._bus.ready) return;
        SameDisplays._putBack(this._bus, a.screen);
    }

    static _putBack(bus, screen) {
        const kept = SameDisplays._kept();
        const names = Object.keys(kept).filter((n) => n !== SameDisplays.WHERE);
        if (!names.length || kept[SameDisplays.WHERE] !== screen) return;
        bus.send(names.map((n) => ['usersetting_sync_cross_' + n, {value: JSON.parse(kept[n]), syncTime: Date.now()}, true]));
        SameDisplays._keep({});
        console.log('[FsCopilot] [Displays] Own options back: ' + names.join(', '));
    }

    // Left from a session the simulator closed in, and FS Copilot isn't running now.
    static leftOver(screen) {
        if (SameDisplays._kept()[SameDisplays.WHERE] !== screen) return;
        const bus = new AvionicsBus(() => { });
        setTimeout(() => SameDisplays._putBack(bus, screen), 3000);
    }

    static _kept() { try { return JSON.parse(GetStoredData(SameDisplays.KEY) || '{}') || {}; } catch (e) { return {}; } }
    static _keep(all) { try { SetStoredData(SameDisplays.KEY, JSON.stringify(all)); } catch (e) { /* no storage here */ } }
}
SameDisplays.KEY = 'FSC_OWN_AVIONICS';
SameDisplays.WHERE = '(screen)';
SameDisplays.LOOK_MS = 500;
SameDisplays.QUIET_MS = 1000;
SameDisplays.BEAT_MS = 15000;    // told again even when nothing changed
SameDisplays.ASK_MS = 60000;
SameDisplays.PAGE_DRAWN_MS = 300;
SameDisplays.ROUTE_MS = 5000;
SameDisplays.PLAN_MS = 6000;     // a plan is loaded piece by piece, with waits for navigation data
SameDisplays.LEG_MS = 10000;

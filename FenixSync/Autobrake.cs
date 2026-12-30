namespace FenixSync;

/// <summary>One reading of the autobrake: what the ON lights say (0 off, 1 LO, 2 MED, 3 MAX) and how often its buttons were clicked.</summary>
/// <param name="Clear">The lights can be trusted: the panel has power and there is no light test.</param>
/// <param name="Rolling">Faster than 30 knots on the ground: braking, or a take-off.</param>
/// <param name="Phase">0 stopped or nearly, 1 moving on the ground, 2 in the air. After a landing the Fenix refuses LO and MED below about 7 knots; MAX is refused in the air.</param>
public readonly record struct BrakeNow(int Sel, bool Clear, bool Rolling, double Clicks, int Phase = 0)
{
    // From the three ON lights. More than one at a time is a light test that is just starting or ending.
    public static BrakeNow From(bool lo, bool med, bool max, bool lampTest, bool power, bool ground, double knots, double clicks) =>
        new(lo ? 1 : med ? 2 : max ? 3 : 0, power && !lampTest && (lo ? 1 : 0) + (med ? 1 : 0) + (max ? 1 : 0) < 2, ground && knots > 30, clicks, !ground ? 2 : knots > 9 ? 1 : 0);
}

/// <summary>
/// Keeps the autobrake the same on both PCs. Each press turns a button over, so sharing presses keeps two PCs that started
/// different, different. Here the ON lights are shared, and only the PC that is wrong presses its own button.
///  * The last pilot who pressed a button decides. Before anybody did: the pilot who made the session.
///  * Switched off without a button (brake pedals, spoilers in): counts from the pilot in control, whose aircraft is the real one.
///  * The DECEL light says nothing: on a slippery runway it stays off while the autobrake works.
///  * While either aircraft rolls fast it's only switched off, never on: no braking out of nowhere.
/// </summary>
/// <param name="press">Clicks a button of this cockpit: 1 LO, 2 MED, 3 MAX.</param>
/// <param name="role">Told by the FS Copilot app: 1 made the session, 0 joined it, -1 not known.</param>
/// <param name="master">This pilot has the controls.</param>
public sealed class Autobrake(string id, Action<int> press, Action<Autobrake.State> send, Action<string> log, Func<long> now, Func<Stamp> next, Func<int> role, Func<bool> master)
{
    public const int Tries = 3; const int Settle = 600, Quiet = 4000, Again = 3000, Every = 3000, Old = 12000, Effect = 2000, Steady = 1000;
    // What one PC tells the other: its own autobrake, and the last decision it knows about.
    public sealed record State(int Sel, bool Clear, bool Rolling, int Decided, Stamp S, int Role);

    BrakeNow? _me; State? _peer, _sent; string _peerId = ""; int _decided, _tried, _settled = -1; Stamp _s; bool _met, _said, _open;
    long _since, _clickAt = -99999, _sentAt = -99999, _peerAt = -99999, _peerSince, _pressedAt = -99999;

    // A reading of the cockpit. own: the click was made by this program.
    public void Read(BrakeNow p, bool own)
    {
        long t = now();
        if (_me is not { } old) { _me = p; _since = t; if (p.Clear) _settled = p.Sel; return; }
        if (p.Clicks != old.Clicks && !own) _clickAt = t;
        if (p.Phase != old.Phase) Fresh();   // refused before doesn't mean refused now
        bool changed = p.Sel != old.Sel || p.Clear != old.Clear; if (changed) _since = t;
        _me = p; if (!changed || !p.Clear) return;
        _open = true;
        // Pressed by the pilot here: that counts at once. Alone, before the first session, it doesn't.
        if (!own && old.Clear && p.Sel != old.Sel && t - _clickAt < Effect) Mine(p.Sel, "here");
    }
    void Mine(int sel, string how) { _settled = sel; _open = false; if (!_met) return; _decided = sel; _s = next(); Fresh(); log($"autobrake {Name(sel)} {how}"); Tell(); }
    static string Name(int s) => s switch { 1 => "LO", 2 => "MED", 3 => "MAX", _ => "off" };
    void Fresh() { _tried = 0; _said = false; }

    public void OnPeer(string peer, State p)
    {
        if (peer != _peerId) { _peerId = peer; _peer = null; Fresh(); }
        _met = true; _peerAt = now(); if (_peer == null || _peer.Sel != p.Sel || _peer.Clear != p.Clear) _peerSince = now();
        _peer = p;
        if (p.S.T > 0 && p.S.Newer(_s)) { _s = p.S; _decided = p.Decided; Fresh(); }
    }
    void Tell() { if (_me is not { } m) return; _sent = new(m.Sel, m.Clear, m.Rolling, _decided, _s, role()); _sentAt = now(); send(_sent); }
    bool PeerLeads(State p) => p.Role != role() && (p.Role == 1 || role() == 1) ? p.Role == 1 : string.CompareOrdinal(_peerId, id) < 0;

    public void Tick(bool connected)
    {
        if (_me is not { } m) return; long t = now();
        // It changed without a button, and stayed so: brake pedals, spoilers. Never a switching on.
        if (_open && m.Clear && t - _since >= Steady)
        {
            _open = false; int was = _settled; _settled = m.Sel;
            if (m.Sel == 0 && was > 0 && master() && t - _pressedAt > Again) Mine(0, "without its button, in the aircraft of the pilot in control");
        }
        if (!connected) { _peer = null; return; }
        if (t - _sentAt > Every || t - _sentAt > 300 && (_sent is not { } s || s.Sel != m.Sel || s.Clear != m.Clear || s.Rolling != m.Rolling || s.S != _s)) Tell();
        if (_peer is not { } p || t - _peerAt > Old || !p.Clear || !m.Clear) return;
        if (p.Sel == m.Sel) { if (t - _since > Settle && t - _peerSince > Settle) Fresh(); return; }
        int want = _s.T > 0 ? _decided : PeerLeads(p) ? p.Sel : m.Sel;
        // The other PC must already be right: never two PCs that press at the same time.
        if (want == m.Sel || want != p.Sel || want != 0 && (m.Rolling || p.Rolling)) return;
        // Right after a press: at once. Otherwise only when both have been steady for a while.
        bool just = _s.T > 0 && _s.By != id && t - _peerSince < Quiet; int wait = just ? Settle : Quiet;
        if (t - _since < wait || t - _peerSince < (just ? 0 : wait) || t - _clickAt < Settle || t - _pressedAt < Again) return;
        if (_tried >= Tries) { if (!_said) { _said = true; log($"autobrake stays {Name(m.Sel)} here, {Name(p.Sel)} there: the button does not react"); } return; }
        _tried++; _pressedAt = t; log($"autobrake: {Name(m.Sel)} -> {Name(want)}, as on the other PC"); press(want == 0 ? m.Sel : want);
    }
}

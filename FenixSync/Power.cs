namespace FenixSync;

// One reading of the external power button: how often it was clicked, its two lights and the ANN LT switch.
public readonly record struct PowerNow(double Clicks, bool On, bool Avail, bool LampTest);

/// <summary>
/// Keeps external power the same on both PCs. Each press turns it over, so sharing presses keeps two PCs that
/// started different, different for ever. Here the ON light is shared, and only the PC that is wrong presses.
///  * The last pilot who switched it decides. Before anybody did: the pilot who made the session.
///  * A light that changes by itself (ground power unplugged, engines, lamp test) is nobody's decision.
///  * Nothing is pressed unless ground power is there on both PCs.
/// </summary>
/// <param name="role">Told by the FS Copilot app: 1 made the session, 0 joined it, -1 not known.</param>
public sealed class Power(string id, Action press, Action<Power.State> send, Action<string> log, Func<long> now, Func<Stamp> next, Func<int> role)
{
    public const int Tries = 3; const int Settle = 600, Quiet = 4000, Again = 4000, Every = 3000, Old = 12000, Effect = 3000;
    // What one PC tells the other: its own lights, and the last decision it knows about.
    public sealed record State(bool On, bool There, bool Decided, Stamp S, int Role);

    PowerNow? _me; long _since, _sentAt = -99999, _peerAt = -99999, _peerSince, _pressedAt = -99999, _clickAt = -99999; bool _before, _met; int _tried; bool _said;
    State? _peer, _sent; string _peerId = ""; bool _decided; Stamp _s;

    static bool There(PowerNow p) => p.On || p.Avail;

    // A reading of the cockpit. own: the click was made by this program.
    public void Read(PowerNow p, bool own)
    {
        if (p.LampTest) { if (_me is { } m) _me = m with { Clicks = p.Clicks }; _since = now(); _clickAt = -99999; return; }   // every light is on
        if (_me is not { } old) { _me = p; _since = now(); return; }
        if (p.Clicks != old.Clicks && !own && now() - _clickAt > 400) { _clickAt = now(); _before = old.On; }
        if (p.On != old.On || p.Avail != old.Avail) _since = now();
        _me = p;
        if (own || p.On == old.On) return;
        // Switched by the pilot here: that counts from now on. Alone, before the first session, it doesn't.
        if (now() - _clickAt < Effect && p.On != _before && There(p) && _met)
        {
            _clickAt = -99999; _decided = p.On; _s = next(); Fresh(); log($"external power switched {Name(p.On)} here"); Tell();
        }
    }
    static string Name(bool on) => on ? "on" : "off";
    void Fresh() { _tried = 0; _said = false; }

    public void OnPeer(string peer, State p)
    {
        if (peer != _peerId) { _peerId = peer; _peer = null; Fresh(); }
        _met = true; _peerAt = now(); if (_peer == null || _peer.On != p.On || _peer.There != p.There) _peerSince = now();
        _peer = p;
        if (p.S.T > 0 && p.S.Newer(_s)) { _s = p.S; _decided = p.Decided; Fresh(); }
    }
    void Tell() { if (_me is not { } m) return; _sent = new(m.On, There(m), _decided, _s, role()); _sentAt = now(); send(_sent); }

    // True when the other pilot's state counts while nobody has switched anything yet.
    bool PeerLeads(State p) => p.Role != role() && (p.Role == 1 || role() == 1) ? p.Role == 1 : string.CompareOrdinal(_peerId, id) < 0;

    public void Tick(bool connected)
    {
        if (_me is not { } m) return; long t = now();
        if (!connected) { _peer = null; return; }
        if (t - _sentAt > Every || t - _sentAt > 300 && (_sent is not { } s || s.On != m.On || s.There != There(m) || s.S != _s)) Tell();
        if (_peer is not { } p || t - _peerAt > Old || !p.There || !There(m)) return;
        if (p.On == m.On) { if (t - _since > Settle && t - _peerSince > Settle) Fresh(); return; }
        bool want = _s.T > 0 ? _decided : PeerLeads(p) ? p.On : m.On;
        // The other PC must already be right: never two PCs that press at the same time.
        if (want == m.On || want != p.On) return;
        // Right after a switch: at once. Otherwise only when both have been steady for a while.
        bool just = _s.T > 0 && _s.By != id && t - _peerSince < Quiet; int wait = just ? Settle : Quiet;
        if (t - _since < wait || t - _peerSince < (just ? 0 : wait) || t - _clickAt < Settle || t - _pressedAt < Again) return;
        if (_tried >= Tries) { if (!_said) { _said = true; log($"external power stays {Name(m.On)} here, {Name(p.On)} there: the button does not react"); } return; }
        _tried++; _pressedAt = t; log($"external power: switching it {Name(want)}, as on the other PC"); press();
    }
}

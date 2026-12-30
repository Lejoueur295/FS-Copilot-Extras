namespace FenixSync;

// One reading of the FCU: the click counts of its controls, the numbers in its windows, and its modes.
public sealed record FcuNow(double[] Counts, double[] Nums, bool[] Flags)
{
    public bool Same(FcuNow o) => Counts.SequenceEqual(o.Counts) && Nums.SequenceEqual(o.Nums) && Flags.SequenceEqual(o.Flags);
}

/// <summary>
/// The FCU and the baro knobs. The Fenix counts: a knob goes up or down by one per click, a pull adds one and a push takes
/// one away. Copying the count itself turns a pull into a push as soon as the two PCs don't start with the same count,
/// so here "3 clicks to the right" and "one pull" travel, in order and confirmed.
/// When both PCs are quiet, the numbers and modes are compared. The last pilot who touched one decides (before anybody
/// did: the pilot who made the session), and the PC that is wrong turns its own knob.
///  * Never corrected: AP, A/THR, LOC, APPR and pushes or pulls of altitude and V/S, which start a climb or a descent.
///  * Heading and V/S are left alone while LOC or APPR is on, and everything that shows dashes.
/// </summary>
/// <param name="turn">Moves a control of this cockpit: clicks, a push (-1) or pull (+1), presses, or a position.</param>
/// <param name="role">Told by the FS Copilot app: 1 made the session, 0 joined it, -1 not known.</param>
public sealed class Fcu(string id, Action<int, int> turn, Action<int, int, long> sendTurn, Action<string, string[]> sendState, Action<string> log, Func<long> now, Func<Stamp> next, Func<int> role)
{
    public enum Kind { Knob, Push, Button, Place }
    public sealed record Control(string Var, Kind Kind, params int[] Items);
    // What can be compared.
    public const int Spd = 0, Hdg = 1, Alt = 2, Vs = 3, Baro1 = 4, Baro2 = 5, Mach = 6, Trk = 7, Scale = 8, Std1 = 9, Std2 = 10, SpdMan = 11, HdgMan = 12, Items = 13;
    static readonly string[] Names = ["speed", "heading", "altitude", "V/S", "baro (left)", "baro (right)", "SPD/MACH", "HDG/TRK", "altitude step", "baro STD (left)", "baro STD (right)", "managed speed", "managed heading"];
    static string N(string path) => FenixSync.Names.V("fcu." + path);
    public static readonly Control[] Controls =
    [
        new(N("speed.knob"), Kind.Knob, Spd), new(N("heading.knob"), Kind.Knob, Hdg), new(N("altitude.knob"), Kind.Knob, Alt), new(N("vertical_speed.knob"), Kind.Knob, Vs),
        new(N("baro_left.knob"), Kind.Knob, Baro1), new(N("baro_right.knob"), Kind.Knob, Baro2),
        new(N("speed.push"), Kind.Push, SpdMan, Spd), new(N("heading.push"), Kind.Push, HdgMan, Hdg), new(N("altitude.push"), Kind.Push), new(N("vertical_speed.push"), Kind.Push, Vs),
        new(N("baro_left.push"), Kind.Push, Std1), new(N("baro_right.push"), Kind.Push, Std2),
        new(N("speed.mach_button"), Kind.Button, Mach), new(N("heading.track_button"), Kind.Button, Trk), new(N("altitude.step"), Kind.Place, Scale),
    ];
    public const int CSpd = 0, CAlt = 2, CSpdPush = 6, CHdgPush = 7, CStd1 = 10, CMach = 12, CTrk = 13, CScale = 14;
    public static readonly string[] Nums = [N("speed.window"), N("heading.window"), N("altitude.window"), N("vertical_speed.window"), N("baro_left.hpa"), N("baro_left.inches"), N("baro_right.hpa"), N("baro_right.inches")];
    public static readonly string[] Flags = [N("power"), N("speed.dashes"), N("heading.dashes"), N("vertical_speed.dashes"), N("speed.mach"), N("heading.track"), N("baro_left.in_inches"), N("baro_right.in_inches"),
        N("baro_left.std"), N("baro_right.std"), N("speed.managed"), N("heading.managed"), N("loc"), N("appr")];
    const int FPower = 0, FSpdDash = 1, FHdgDash = 2, FVsDash = 3, FMach = 4, FTrk = 5, FInch = 6, FStd = 8, FSpdMan = 10, FHdgMan = 11, FLoc = 12, FAppr = 13;
    static readonly int[] Order = [Mach, Trk, SpdMan, HdgMan, Scale, Std1, Std2, Spd, Hdg, Alt, Vs, Baro1, Baro2];

    public const int Tries = 3; const int Every = 3000, Old = 12000, Gather = 80, Steady = 3000, SteadyMode = 8000, After = 2500;
    // What is compared, as whole numbers.
    sealed class View { public int[] V = new int[Items]; public int F; public bool On(int flag) => (F & 1 << flag) != 0; }

    FcuNow? _raw; View? _me, _peer; readonly long[] _myAt = new long[Items], _peerAt = new long[Items]; long _heard = -99999, _sentAt = -99999, _touched = -99999, _acted = -99999; string _sent = "", _peerId = ""; int _peerRole = -1; bool _met;
    readonly Stamp[] _s = new Stamp[Items]; readonly int[] _tried = new int[Items], _aim = new int[Items]; readonly bool[] _said = new bool[Items];
    readonly int[] _own = new int[Controls.Length]; readonly long[] _ownAt = new long[Controls.Length]; (int C, int D, long At, long S)? _out;

    static View Look(FcuNow p)
    {
        var v = new View(); for (int i = 0; i < p.Flags.Length; i++) if (p.Flags[i]) v.F |= 1 << i;
        int R(double d) => (int)Math.Round(d);
        for (int i = 0; i < 4; i++) v.V[i] = R(p.Nums[i]);
        for (int b = 0; b < 2; b++) { v.V[Baro1 + b] = v.On(FInch + b) ? R(p.Nums[5 + b * 2] * 100) : R(p.Nums[4 + b * 2]); v.V[Std1 + b] = v.On(FStd + b) ? 1 : 0; }
        v.V[Mach] = v.On(FMach) ? 1 : 0; v.V[Trk] = v.On(FTrk) ? 1 : 0; v.V[Scale] = R(p.Counts[CScale]); v.V[SpdMan] = v.On(FSpdMan) ? 1 : 0; v.V[HdgMan] = v.On(FHdgMan) ? 1 : 0;
        return v;
    }

    // ---------------------------------------------------------------- what the pilot does here
    public void Read(FcuNow p)
    {
        long t = now(); var old = _raw; _raw = p; var v = Look(p);
        for (int i = 0; i < Items; i++) if (_me == null || _me.V[i] != v.V[i] || _me.F != v.F) _myAt[i] = _me == null || _me.V[i] != v.V[i] || Dashes(_me, i) != Dashes(v, i) ? t : _myAt[i];
        _me = v; if (old == null || Reloaded(old, p)) return;
        for (int c = 0; c < Controls.Length; c++)
        {
            int d = (int)Math.Round(p.Counts[c] - old.Counts[c]); if (d == 0) continue;
            var k = Controls[c].Kind;
            if (k == Kind.Button) { int from = (int)Math.Round(old.Counts[c]), to = (int)Math.Round(p.Counts[c]); d = d is > 0 and <= 8 ? (to + 1 >> 1) - (from + 1 >> 1) : (to & 1) != 0 ? 1 : 0; }
            if (_own[c] != 0 && t - _ownAt[c] > 4000) _own[c] = 0;
            if (k == Kind.Place) { if (_own[c] != 0) { _own[c]--; continue; } d = (int)Math.Round(p.Counts[c]) + 1; }
            else if (_own[c] != 0 && Math.Sign(_own[c]) == Math.Sign(d)) { int mine = Math.Sign(d) * Math.Min(Math.Abs(d), Math.Abs(_own[c])); _own[c] -= mine; d -= mine; }
            if (d != 0) Touched(c, d, t);
        }
    }
    // An aircraft that is loaded again starts with every count at 0: that is nobody's hand.
    static bool Reloaded(FcuNow a, FcuNow b)
    {
        int changed = 0; bool far = false;
        for (int c = 0; c < Controls.Length; c++)
        {
            if (Controls[c].Kind == Kind.Place) continue;
            if (b.Counts[c] != 0) return false;
            double d = Math.Abs(a.Counts[c]); if (d > 0) changed++; far |= d > 30;
        }
        return changed > 1 || far;
    }
    void Touched(int c, int d, long t)
    {
        _touched = t; if (!_met) return;   // alone, before the first session: it doesn't count
        var s = next(); foreach (var i in Controls[c].Items) Decide(i, s);
        if (_out is { } o && o.C == c && Controls[c].Kind == Kind.Knob) { _out = (c, o.D + d, o.At, s.T); return; }
        Flush(); _out = (c, d, t, s.T); if (Controls[c].Kind != Kind.Knob) Flush();
    }
    void Flush() { if (_out is not { } o) return; _out = null; if (o.D != 0) sendTurn(o.C, o.D, o.S); }
    void Decide(int item, Stamp s) { if (s.T <= 0 || !s.Newer(_s[item])) return; _s[item] = s; _tried[item] = 0; _said[item] = false; }
    void Own(int c, int d)
    {
        _own[c] = Controls[c].Kind switch { Kind.Button => _own[c] + d, Kind.Place => (int)Math.Round(_raw!.Counts[c]) == d - 1 ? _own[c] : 1, _ => _own[c] + d }; _ownAt[c] = now(); turn(c, d);
    }

    // ---------------------------------------------------------------- what the other pilot does
    // The other pilot moved a control. d = 0: that was too long ago, only the time counts.
    public void OnTurn(int c, int d, Stamp s)
    {
        if (c < 0 || c >= Controls.Length) return;
        foreach (var i in Controls[c].Items) Decide(i, s);
        _acted = now(); if (d != 0 && _raw != null && Math.Abs(d) <= 1000) Own(c, d);
    }
    public void OnState(string peer, string state, string[] stamps)
    {
        var x = state.Split(' '); if (x.Length != Items + 2 || stamps.Length != Items) return;
        if (peer != _peerId) { _peerId = peer; _peer = null; Array.Clear(_tried); Array.Clear(_said); }
        var v = new View { F = int.Parse(x[0]) }; _peerRole = int.Parse(x[1]); long t = now(); _heard = t; _met = true;
        for (int i = 0; i < Items; i++)
        {
            v.V[i] = int.Parse(x[i + 2]); if (_peer == null || _peer.V[i] != v.V[i] || Dashes(_peer, i) != Dashes(v, i)) _peerAt[i] = t;
            if (stamps[i].Split('|') is { Length: 2 } a) Decide(i, new(long.Parse(a[0]), a[1]));
        }
        _peer = v;
    }

    // ---------------------------------------------------------------- comparing
    static bool Dashes(View v, int item) => item switch { Spd => v.On(FSpdDash), Hdg => v.On(FHdgDash), Vs => v.On(FVsDash), _ => false };
    static bool Approach(View v) => v.On(FLoc) || v.On(FAppr);
    // False where a difference means nothing, or a correction could do harm.
    static bool CanCompare(View a, View b, int item) => item switch
    {
        Spd => a.V[Mach] == b.V[Mach] && !Dashes(a, Spd) && !Dashes(b, Spd),
        Hdg => a.V[Trk] == b.V[Trk] && !Dashes(a, Hdg) && !Dashes(b, Hdg) && !Approach(a) && !Approach(b),
        Vs => a.V[Trk] == b.V[Trk] && !Dashes(a, Vs) && !Dashes(b, Vs) && !Approach(a) && !Approach(b),
        HdgMan => !Approach(a) && !Approach(b),
        Baro1 or Baro2 => a.On(FInch + item - Baro1) == b.On(FInch + item - Baro1) && a.V[Std1 + item - Baro1] == 0 && b.V[Std1 + item - Baro1] == 0,
        _ => true,
    };
    bool PeerDecides(int item) => _s[item].T > 0 ? _s[item].By != id : _peerRole != role() && (_peerRole == 1 || role() == 1) ? _peerRole == 1 : string.CompareOrdinal(_peerId, id) < 0;

    void Tell(long t)
    {
        if (_me is not { } m) return; var s = $"{m.F} {role()} {string.Join(' ', m.V)}";
        if (t - _sentAt < 300 || s == _sent && t - _sentAt < Every) return;
        _sent = s; _sentAt = t; sendState(s, [.. _s.Select(x => x.T > 0 ? $"{x.T}|{x.By}" : "")]);
    }
    public void Tick(bool connected)
    {
        long t = now(); if (_out is { } o && t - o.At >= Gather) Flush();
        if (!connected) { _peer = null; _out = null; return; }
        Tell(t);
        if (_me is not { } m || _peer is not { } p || t - _heard > Old || !m.On(FPower) || !p.On(FPower)) return;
        foreach (int i in Order)
        {
            if (!CanCompare(m, p, i)) continue;
            if (m.V[i] == p.V[i]) { _tried[i] = 0; _said[i] = false; continue; }
            int wait = i is SpdMan or HdgMan ? SteadyMode : Steady;
            if (!PeerDecides(i) || t - _touched < After || t - _acted < After || t - _myAt[i] < wait || t - _peerAt[i] < wait) continue;
            if (_aim[i] != p.V[i]) { _aim[i] = p.V[i]; _tried[i] = 0; _said[i] = false; }
            if (_tried[i] >= Tries) { if (!_said[i]) { _said[i] = true; log($"FCU: {Names[i]} stays {Show(i, m)} here, {Show(i, p)} there"); } continue; }
            _tried[i]++; _acted = t; log($"FCU: {Names[i]} {Show(i, m)} -> {Show(i, p)}, as on the other PC"); Correct(i, m, p.V[i]); return;   // one at a time
        }
    }
    static string Show(int i, View v) => i is Mach ? v.V[i] == 1 ? "MACH" : "SPD" : i is Trk ? v.V[i] == 1 ? "TRK" : "HDG" : i is Scale ? v.V[i] == 1 ? "1000" : "100" : i >= Std1 ? v.V[i] == 1 ? "on" : "off" : v.V[i].ToString();
    void Correct(int i, View m, int want)
    {
        int d = want - m.V[i];
        switch (i)
        {
            case Mach: Own(CMach, 1); break;
            case Trk: Own(CTrk, 1); break;
            case Scale: Own(CScale, want + 1); break;
            case Std1 or Std2: Own(CStd1 + i - Std1, want == 1 ? 1 : -1); break;   // pull = STD
            case SpdMan or HdgMan: Own(i == SpdMan ? CSpdPush : CHdgPush, want == 1 ? -1 : 1); break;   // push = managed
            case Hdg: Own(i, ((d + 540) % 360 + 360) % 360 - 180); break;
            case Vs: Own(i, (int)Math.Round(d / 100.0)); break;
            case Alt:
                // In steps of 1000 the knob goes to whole thousands only.
                bool thousands = m.V[Scale] == 1, fine = thousands && (m.V[Alt] % 1000 != 0 || want % 1000 != 0);
                if (fine) turn(CScale, 1); Own(CAlt, d / (thousands && !fine ? 1000 : 100)); if (fine) { turn(CScale, 2); _own[CScale] = 2; _ownAt[CScale] = now(); }
                break;
            default: Own(i, d); break;
        }
    }
}

// Moves the controls of this cockpit for the other pilot, one after the other, each from the count it has at that
// moment.
public sealed class FcuHands(Action<int, double> set)
{
    readonly System.Collections.Concurrent.ConcurrentQueue<(int C, int D)> _jobs = new(); int _c, _left; KeyPress? _press; long _at = -99999, _frame = -99;
    public void Add(int c, int d) => _jobs.Enqueue((c, d));
    // Call after every reading.
    public void Step(double[] counts, long frame, long now)
    {
        if (_press != null) { if (!_press.Step(counts[_c], frame, now)) return; _press = null; _left--; _at = now; }
        if (frame - _frame < 3) return;   // the count must have been read again after the last move
        if (_left == 0)
        {
            if (!_jobs.TryPeek(out var j) || now - _at < (Fcu.Controls[j.C].Kind == Fcu.Kind.Knob && j.C == _c ? 40 : 150)) return;
            _jobs.TryDequeue(out j); (_c, _left) = j;
            if (Fcu.Controls[_c].Kind == Fcu.Kind.Knob) while (_jobs.TryPeek(out var n) && n.C == _c && _jobs.TryDequeue(out n)) _left += n.D;
            if (_left == 0) return;
        }
        else if (now - _at < 150) return;   // the next push, pull or press of the same job
        _at = now; _frame = frame; int c = _c;
        switch (Fcu.Controls[c].Kind)
        {
            case Fcu.Kind.Button: _press = new KeyPress(counts[c], 100, v => set(c, v)); _press.Step(counts[c], frame, now); break;
            case Fcu.Kind.Push: int by = Math.Sign(_left); _left -= by; set(c, Math.Round(counts[c]) + by); break;
            case Fcu.Kind.Place: set(c, _left - 1); _left = 0; break;
            default: set(c, Math.Round(counts[c]) + _left); _left = 0; break;
        }
    }
}

// FenixSync: keeps the MCDU and the EFB of two Fenix A320s the same. Rule everywhere: the newest change wins,
// whoever made it and whoever is flying. * MCDU keys travel here (not through the FS Copilot profile): numbered,
// confirmed, pressed in order. * When both are quiet the screens are compared, the PC with the older page, entry
// or scratchpad corrects itself. * The waypoints on the F-PLN page are compared too (Route.cs): only a change that
// explains the whole difference is repeated. * Takeoff data, alternate, cruise level and landing flaps are
// compared on any page (Fms.cs). * External power is compared by its ON light (Power.cs): the PC that is wrong
// presses its own button. * The autobrake is compared by its ON lights in the same way (Autobrake.cs). * The FCU
// and baro knobs travel as clicks, pushes and pulls, and their numbers are compared (Fcu.cs). * Every EFB field
// carries the time of its last change, the tables are compared every few seconds.
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace FenixSync;

public interface ISim { Action<int, string, int>? LocalKey { set; } void Press(int cdu, string key, int holdMs); void CancelQueued(); bool Busy { get; } }
public interface IFenix { void Write(string name, string type, string value); }

public sealed record FieldDef(string Name, string Type);

public sealed class Engine
{
    public static readonly FieldDef[] Fields = [.. Names.All.Tablet.Select(v => new FieldDef(v.Name, v.Type))];
    static readonly string[] PageKeys = [.. Names.All.McduPageKeys];
    // Pages whose lines always mean the same field, so an entry can be typed again safely. Never the flight plan.
    static readonly Regex FixedPage = new(@"INIT|TAKE ?OFF|\bCLB\b|\bCRZ\b|\bDES\b|\bAPPR\b|GO ?AROUND|RAD|FUEL PRED");
    const int Quiet = 2500, TableEvery = 5000, PeerGone = 20000, Tries = 2;

    sealed class Field { public string? Read, Value; public Stamp S; public long WriteAt, AskedAt = -99999, SentAt = -99999; public int Writes; public bool Waiting; }
    sealed class Edit { public string Title = "", Lsk = "", Text = "", Line = ""; public Stamp S; public int Tried; public bool Done; }
    sealed class Cdu
    {
        public Screen? Now; public string Buf = ""; public Stamp Page, Pad; public List<string> Recipe = []; public string LastTitle = ""; public string? Left;
        public long NavAt = -9999; public bool Hasty;   // a key came before the page of the last one can have been open
        public long KeyAt; public int PageTried, PadTried, Wiped; public PState? Peer; public Dictionary<string, Edit> Edits = [];
        public (string Title, string Lsk, string Text, string Before, long At, Stamp S)? Pending; public string SentP = "";
        public (RouteEdit Edit, Route Before, long At, Stamp S)? RoutePending; public List<(RouteEdit Edit, Stamp S)> Theirs = []; public (RouteEdit Edit, Route Before)? Dup; public long RepeatAt = -99999; public RouteEdit? Repeated; public int Repeats; public long LskAt = -99999, DiffAt = -1; public string DiffSaid = "";
        public (string Key, Stamp S, string TitleBefore, bool Nav)? Last;
    }
    sealed class Peer { public bool Counted; public long Heard; public long Acked, Got, Need; public readonly HashSet<long> Entries = []; }
    public sealed class PState { public int C { get; set; } public string Title { get; set; } = ""; public string Scr { get; set; } = ""; public bool Typed { get; set; } public string[] Recipe { get; set; } = []; public long Pt { get; set; } public string Pb { get; set; } = ""; public long St { get; set; } public string Sb { get; set; } = ""; public string[]? Rt { get; set; } public bool Tm { get; set; } }
    public sealed class Msg
    {
        public string T { get; set; } = ""; public string Id { get; set; } = "";
        public long N { get; set; } public int C { get; set; } public string? K { get; set; } public int H { get; set; } public long S { get; set; } public string? By { get; set; }
        public int I { get; set; } public string? V { get; set; } public string? Title { get; set; } public string? Line { get; set; }
        public string[]? Tab { get; set; } public PState? P { get; set; } public string? To { get; set; }
    }

    public readonly string Id; readonly ISim _sim; readonly IFenix _fenix; readonly Action<string, bool> _send; readonly Action<string> _log; readonly Func<long> _now, _utc;
    public IEfb? Efb; public Options? Opt; public Power? Pwr; public Fcu? Fcu; public Autobrake? Brk; public Fms? Data;
    // FCU: turn moves a control of this cockpit.
    public Fcu NewFcu(Action<int, int> turn, Func<int> role) => Fcu = new(Id, turn, (c, d, t) =>
    {
        if (!HasPeer) return;
        var m = new Msg { T = "K", N = ++_seq, C = FcuKey, K = c.ToString(), I = d, S = t }; _keys.Add((m, _now())); Send(m, true);
    }, (v, s) => Send(new Msg { T = "U", V = v, Tab = s }), _log, _now, Next, role);
    const int FcuKey = 20;
    // External power: press clicks the button of this cockpit.
    public Power NewPower(Action press, Func<int> role) => Pwr = new(Id, press, s => Send(new Msg { T = "X", C = (s.On ? 1 : 0) + (s.There ? 2 : 0) + (s.Decided ? 4 : 0), S = s.S.T, By = s.S.By, I = s.Role }, true), _log, _now, Next, role);
    // Autobrake: press clicks a button of this cockpit.
    public Autobrake NewBrake(Action<int> press, Func<int> role, Func<bool> master) => Brk = new(Id, press, s => Send(new Msg { T = "B", C = s.Sel + (s.Clear ? 4 : 0) + (s.Rolling ? 8 : 0), H = s.Decided, S = s.S.T, By = s.S.By, I = s.Role }, true), _log, _now, Next, role, master);
    // What the flight computers hold.
    public Fms NewFms(Func<int> role) => Data = new(Id, _fenix.Write, Visit, s => Send(new Msg { T = "M", K = s.Phase, V = string.Join(';', s.Values), Tab = [.. s.When.Select((t, i) => t == 0 ? "" : $"{t}|{s.Who[i]}")], I = s.Role }), _log, _now, role);
    public void SendOptions(int rank, string json) => Send(new Msg { T = "O", C = rank, V = json });
    readonly Tab[] _t = [new(), new(), new()];
    sealed class Tab { public string? Route; public string[] Tabs = []; public bool Own; public Stamp S; public long At = -99999; public int Tried; public string Sent = ""; public Msg? Peer; }
    readonly Field[] _f = Fields.Select(_ => new Field()).ToArray(); readonly Cdu[] _c = [new(), new()];
    readonly Dictionary<string, Peer> _peers = []; readonly List<(Msg M, long SentAt)> _keys = []; readonly SortedDictionary<long, Msg> _wait = [];
    long _seq, _clock, _tableAt, _localKeyAt = -99999; bool _haveFields;
    static readonly JsonSerializerOptions J = new() { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault };

    public Engine(string id, ISim sim, IFenix fenix, Action<string, bool> send, Action<string> log, Func<long> now, Func<long> utc)
    {
        Id = id; _sim = sim; _fenix = fenix; _send = send; _log = log; _now = now; _utc = utc; _tableAt = now();
        sim.LocalKey = OnLocalKey;
    }

    Stamp Next() { _clock = Math.Max(_utc(), _clock + 1); return new(_clock, Id); }
    void Seen(long t) { if (t > _clock) _clock = t; }
    void Send(Msg m, bool urgent = false) { m.Id = Id; _send(JsonSerializer.Serialize(m, J), urgent); }
    public bool HasPeer => _peers.Values.Any(p => _now() - p.Heard < PeerGone);

    // An entry is told three times, in case it gets lost, with the number of its last key: before that key has
    // arrived there is nothing to correct.
    readonly List<(Msg M, long At)> _entries = [];
    void SendEntry(Msg m) { m.I = (int)_seq; Send(m); foreach (int wait in new[] { 1000, 3000 }) _entries.Add((m, _now() + wait)); }
    bool KeysMissing => _wait.Count > 0 || _peers.Values.Any(p => p.Got < p.Need);

    // ---------------------------------------------------------------- MCDU keys
    static string? Char(string k) => k.Length == 1 ? k : k switch { "DOT" => ".", "SLASH" => "/", "SPACE" => " ", "MINUS" => "-", _ => null };
    static bool IsLsk(string k) => k.StartsWith("LSK");

    void OnLocalKey(int cdu, string key, int hold)
    {
        if (_visit is { } a && Fms.Listed(a.Item)) { Leave(stop: true, back: true); if (a.Cdu == cdu && PageKeys.Contains(key)) _sim.Press(cdu, key, 80); }   // what was half chosen goes off first
        else if (_visit != null) Leave(stop: true, back: _visit.Cdu != cdu || !PageKeys.Contains(key));   // his own page key already shows what he wants
        _localKeyAt = _now(); _sim.CancelQueuedHeal(ref _healing);
        var on = IsLsk(key) && _now() - _c[cdu - 1].KeyAt > 700 ? _c[cdu - 1].Now : null; string[] way = [.. _c[cdu - 1].Recipe];
        var s = Next(); Track(cdu, key, s, local: true); _c[cdu - 1].SentP = "";
        if (!HasPeer) return;
        var m = new Msg { T = "K", N = ++_seq, C = cdu, K = key, H = hold, S = s.T, Title = on?.Title, Tab = on == null || way.Length == 0 ? null : way, Line = on?.Scratch, V = Row(on, key), I = !IsLsk(key) ? 0 : _c[cdu - 1].Last?.Nav == true ? 1 : 2 };
        _keys.Add((m, _now())); Send(m, true);
    }
    bool _healing, _opening; Stamp _line; /* the last line key or CLR of either pilot */

    // What a key does to the page and the scratchpad, so that both PCs know who changed them last.
    void Track(int cdu, string key, Stamp s, bool local, int opened = 0 /* what the pressing pilot's own screen said: 1 it opens a page, 2 it does not */)
    {
        var c = _c[cdu - 1]; long now = _now(); var scr = c.Now;
        bool settled = now - c.KeyAt > 700; c.KeyAt = now;
        string pad = settled && scr != null ? scr.Scratch : c.Buf;
        bool nav = PageKeys.Contains(key) || key.StartsWith("ARROW");
        if (IsLsk(key) && scr != null && c.Buf == "")
        {
            var v = scr.Value(key); nav = key[4] == 'L' ? v.StartsWith('<') : v.EndsWith('>');
            // On the flight plan a line key opens LAT REV or VERT REV. Without that step the way to ARRIVAL ended
            // at the first waypoint's VERT REV.
            if (scr.Route is { } plan && scr.Scratch == "") nav = !(plan.Tmpy && key[3] == '6');
        }
        if (opened > 0) nav = opened == 1;
        if (IsLsk(key)) Data?.Used(scr?.Title ?? "", key, s);
        c.Last = (key, s, c.LastTitle, nav); if (IsLsk(key) || key == "CLEAR") _line = s;
        c.Left = local && IsLsk(key) && !nav && scr != null && s.T - c.Page.T > 700 ? scr.Title : null;   // only here: on the other PC the screen is behind the keys
        if (PageKeys.Contains(key)) { c.Page = s; c.PageTried = 0; c.Recipe = [key]; c.Hasty = false; }
        else if (nav) { c.Page = s; c.PageTried = 0; c.Recipe.Add(key); if (c.Recipe.Count > 12) c.Recipe.Clear(); c.Hasty |= local && now - c.NavAt < Opens; }
        if (nav) c.NavAt = now;
        if (Char(key) is { } ch) { c.Buf = key == "MINUS" && c.Buf.EndsWith('-') ? c.Buf[..^1] + "+" : c.Buf + ch; c.Pad = s; c.PadTried = 0; }
        else if (key == "CLEAR") { c.Buf = c.Buf == "" && pad == "" ? "CLR" : c.Buf == "CLR" || c.Buf == "" ? "" : c.Buf[..^1]; c.Pad = s; c.PadTried = 0; }
        else if (IsLsk(key))
        {
            if (local && c.Buf != "" && scr is { Route: null } && FixedPage.IsMatch(scr.Title)) c.Pending = (scr.Title, key, c.Buf, scr.Value(key), now, s);
            // Two line keys in a second: the page read here may be the old one, so that change isn't kept.
            var was = c.RoutePending;
            if (local) c.RoutePending = now - c.LskAt > 1000 && scr?.Route is { } route && route.Pressed(key, c.Buf) is { } made ? (made, route, now, s) : null;
            // Several waypoints with this name: the line chosen belongs to the change.
            if (local && scr is { Duplicates: true } && (c.Dup ?? (was is { } w ? (w.Edit, w.Before) : null)) is { } dup && scr.Line(key) is { } pick && pick.StartsWith('*'))
            { dup.Edit.Pick = pick; c.RoutePending = (dup.Edit, dup.Before, now, s); }
            if (local) c.Dup = null;
            c.LskAt = now; c.Buf = "";
            c.Pad = s; c.PadTried = 0;
        }
    }

    void OnKey(Msg m)
    {
        var p = _peers[m.Id];
        if (m.N <= p.Got) { Send(new Msg { T = "A", To = m.Id, N = p.Got }, true); return; }
        _wait[m.N] = m;
        if (p.Got == 0 && m.H < 0) return;
        while (_wait.Remove(p.Got + 1, out var k))
        {
            p.Got++; Seen(k.S);
            if (_visit != null && k.C < 10) Leave(stop: true, back: true);
            if (k.C == FcuKey) { Fcu?.OnTurn(int.Parse(k.K!), k.I, new(k.S, k.Id)); continue; }
            if (k.C > 10) { if (k.C <= 13 && k.V != null) { Touch(k.C - 11, new(k.S, k.Id)); Data?.Used("", "", new(k.S, k.Id)); Efb?.Replay(k.C - 11, k.V); } continue; }
            // What he showed before this key says nothing any more. A page being opened here is the one he pressed
            // it on: that is finished first, typing stops.
            if (_healing && !_opening && k.C < 10) _sim.CancelQueuedHeal(ref _healing);
            _c[k.C - 1].Peer = null; var press = SamePage(k); Track(k.C, k.K!, new(k.S, k.Id), local: false, k.I); if (press != null) _sim.Press(k.C, press, k.H);
        }
        Send(new Msg { T = "A", To = m.Id, N = p.Got }, true);
    }

    // A line key does what stands beside it. On another page it did something else here, and the flight plans were
    // different from then on.
    static string? Row(Screen? s, string key) => !IsLsk(key) || s == null ? null : s.Route?.Rows[key[3] - '1'] ?? Arrival.Item(s, key);
    // What to press for the other pilot's key, null: nothing, it would do something else here.
    string? SamePage(Msg k)
    {
        var key = k.K!;
        if (!IsLsk(k.K!) || k.Title == null || _sim.Busy || _c[k.C - 1] is not { Now: { } s } c || _now() - c.KeyAt < 900) return key;
        if (k.Line == "" && Typed(s)) foreach (var x in Clear(s)) _sim.Press(k.C, x, 80);
        static string Bare(string t) => Regex.Replace(t.Replace("TMPY", ""), @"\s+", " ").Trim();   // a change not inserted yet: the same page
        // Runways and STARs are chosen by name: both lists have the same title, and a list may be scrolled.
        if (Bare(s.Title) == Bare(k.Title) && k.V != null && Arrival.Page(s))
        {
            if (Arrival.Item(s, key) == k.V) return key;
            var other = Arrival.Find(s, t => t == k.V, key[4]); _log($"MCDU {k.C}: {k.V} is {(other == null ? "not on this page, left out" : "beside " + other + " here")}"); return other;
        }
        bool scrolled = k.V != null && Row(s, k.K!) is { } row && row != k.V;   // the same page, but another waypoint beside this key
        if (Bare(s.Title) == Bare(k.Title) && !scrolled || k.Tab is not { Length: > 0 } way) return key;
        _log($"MCDU {k.C}: page {s.Title} -> {k.Title} first, then the other pilot's {k.K}");
        foreach (var x in KeyRule.Safe(way)) _sim.Press(k.C, x, 80);
        c.Recipe = [.. way]; return k.V != null && (k.Title.StartsWith("ARRIVAL") || k.Title.StartsWith("DEPARTURE")) ? $"{key}@{k.V}" : FixedPage.IsMatch(k.Title) ? $"{key}={k.Title}" : key;   // pressed only if that page is really there: the entry is compared later anyway
    }

    // ---------------------------------------------------------------- MCDU screens
    public void OnDisplay(int cdu, string? xml)
    {
        var s = Screen.Parse(xml); if (s == null) return;
        var c = _c[cdu - 1]; c.Now = s; c.LastTitle = s.Title;
        Learn(c, s);
        // INSERT and the like go to another page by themselves: the keys pressed so far don't lead there.
        if (c.Left != null && _now() - c.KeyAt > 2500) c.Left = null;
        else if (c.Left != null && s.Title != c.Left && _now() - c.KeyAt > 250) { c.Left = null; c.PageTried = 0; c.Recipe = s.Route != null ? ["FPLN"] : []; }
        if (c.Pending is { } e && _now() - e.At > 1200)
        {
            c.Pending = null;
            if (s.Title == e.Title && (s.Value(e.Lsk) != e.Before || s.Scratch == ""))
            {
                var ed = new Edit { Title = e.Title, Lsk = e.Lsk, Text = e.Text, Line = s.Value(e.Lsk), S = e.S, Done = true };
                c.Edits[e.Title + e.Lsk] = ed;
                SendEntry(new Msg { T = "E", C = cdu, Title = ed.Title, K = ed.Lsk, V = ed.Text, Line = ed.Line, S = ed.S.T });
            }
        }
        if (c.RoutePending is { } q && _now() - q.At > 1200)
        {
            c.RoutePending = null; if (s.Duplicates && q.Edit is { Kind: "I", Pick: "" }) c.Dup = (q.Edit, q.Before);
            // This pilot decided about this waypoint last: an older change of the other one must not undo it.
            c.Theirs.RemoveAll(e => e.Edit.Text == q.Edit.Text && !e.S.Newer(q.S));
            if (s.Route is { } after && q.Before.Took(q.Edit, after) && HasPeer)
                SendEntry(new Msg { T = "F", C = cdu, K = q.Edit.Kind, V = q.Edit.Text, Title = q.Edit.Prev, Line = q.Edit.Next, H = q.Edit.AtDisc ? 1 : 0, S = q.S.T, Tab = q.Edit.Pick == "" ? null : [q.Edit.Pick] });
        }
        if (_now() - c.KeyAt > 1500 && !_sim.Busy && c.Pending == null) c.Buf = c.Pad.T > 0 && Typed(s) ? s.Scratch : "";
    }
    // Messages such as GPS PRIMARY belong to one aircraft, only typed text is copied.
    static bool Typed(Screen s) => !s.Notice && IsTyped(s.Scratch);
    static bool IsTyped(string s) => s != "" && !Regex.IsMatch(s, "GPS PRIMARY|NOT |INVALID|FORMAT|ENTER |CHECK|ERROR|OUT OF|ENTRY|INITIALIZE|RECEIVED|DECEL|SELECT|UPLINK|DEST EFOB|NAV ACCUR|LIST|USING|ALREADY|PLEASE|AWAITING|REENTER|TUNE|SET ");

    PState State(int cdu)
    {
        var c = _c[cdu - 1]; var s = c.Now!;
        return new PState { C = cdu, Title = s.Title, Scr = s.Scratch, Typed = c.Buf != "" && s.Scratch == c.Buf, Recipe = [.. c.Recipe], Pt = c.Page.T, Pb = c.Page.By ?? "", St = c.Pad.T, Sb = c.Pad.By ?? "", Rt = s.Route?.All, Tm = s.Route?.Tmpy ?? false };
    }

    // The change was made by the other PC: later, or the same key which only took effect over there.
    bool TheirsWins(Stamp theirs, Stamp mine) => theirs.T > 0 && (theirs == mine ? theirs.By != Id : theirs.Newer(mine));

    static IEnumerable<string> TypeKeys(string text)
    {
        if (text == "CLR") { yield return "CLEAR"; yield break; }
        foreach (char ch in text)
            switch (ch)
            {
                case '.': yield return "DOT"; break; case '/': yield return "SLASH"; break; case ' ': yield return "SPACE"; break;
                case '-': yield return "MINUS"; break; case '+': yield return "MINUS"; yield return "MINUS"; break;
                default: yield return ch.ToString(); break;
            }
    }
    static bool CanType(string t) => t.All(ch => ch is >= 'A' and <= 'Z' or >= '0' and <= '9' or '.' or '/' or ' ' or '-' or '+');
    void Heal(int cdu, IEnumerable<string> keys, string why)
    {
        _log($"MCDU {cdu}: {why}"); _healing = true; _opening = false;
        foreach (var k in keys) _sim.Press(cdu, k, 80);
        _c[cdu - 1].KeyAt = _now();
    }
    // Which page a way of keys leads to, as seen here. A pilot can be faster than the Fenix opens its pages (above
    // all on a real MCDU): it drops the key that came too early, and that key must leave the way, or the other PC
    // opens a page that isn't here.
    const int Opens = 400; readonly Dictionary<string, string> _leads = new() { ["INIT"] = "INIT" };
    static bool Scrolls(string key) => key is "ARROW_UP" or "ARROW_DOWN";
    void Learn(Cdu c, Screen s)
    {
        if (c.Recipe.Count == 0 || c.Page.By != Id || _sim.Busy || _now() - c.KeyAt < 1000) return;
        if (!c.Hasty) { _leads[string.Join(' ', c.Recipe)] = s.Title; if (_leads.Count > 200) _leads.Clear(); return; }
        c.Hasty = false; if (_leads.GetValueOrDefault(string.Join(' ', c.Recipe)) == s.Title) return;
        for (int n = c.Recipe.Count - 1; n > 0 && !Scrolls(c.Recipe[n]); n--)
            if (_leads.GetValueOrDefault(string.Join(' ', c.Recipe.Take(n))) == s.Title) { c.Recipe = [.. c.Recipe.Take(n)]; c.SentP = ""; return; }
    }
    // What the MCDU says when it refuses an entry. One CLR brings the refused text back, and typing over the
    // message adds to that text.
    static bool Refused(string s) => Regex.IsMatch(s, "NOT ALLOWED|NOT IN|NOT ACCEPTED|INVALID|FORMAT|ENTRY|OUT OF|ERROR");
    // Takes a refusal off first, the next look then sees the text behind it.
    bool Wipe(int cdu, Screen s)
    {
        var c = _c[cdu - 1]; if (!Refused(s.Scratch)) { if (s.Scratch == "") c.Wiped = 0; return false; }
        if (c.Wiped++ >= Tries) return false;
        Heal(cdu, ["CLEAR"], $"\"{s.Scratch}\" goes off before typing"); return true;
    }
    static IEnumerable<string> Clear(Screen s) => Enumerable.Repeat("CLEAR", s.Scratch == "" ? 0 : Typed(s) && s.Scratch != "CLR" ? s.Scratch.Length : 1);

    void CheckScreen(int cdu)
    {
        var c = _c[cdu - 1]; long now = _now();
        if (_visit != null) return;   // this program is on another page for a moment: the other PC need not know
        if (_sim.Busy) { c.KeyAt = now; return; }
        if (_healing && _c.All(x => now - x.KeyAt > 600)) _healing = false;
        if (c.Now is not { } s || now - c.KeyAt < Quiet || now - _localKeyAt < Quiet || _keys.Count > 0 || KeysMissing || !HasPeer) return;
        var mine = State(cdu); var js = JsonSerializer.Serialize(mine);
        if (js != c.SentP) { c.SentP = js; Send(new Msg { T = "P", P = mine }); }
        if (c.Peer is not { } p) return;
        if (s.Duplicates && c.Repeated is { Pick: not "" } r && now - c.RepeatAt < 15000 && Enumerable.Range(1, 6).Select(i => $"LSK{i}L").Where(k => s.Line(k) == r.Pick).ToArray() is { Length: 1 } same)
        { c.RepeatAt = -99999; Heal(cdu, same, $"F-PLN: the same {r.Text} as the other pilot chose"); return; }
        if (s.Route is { } here && p.Rt is { } there) { if (CheckRoute(cdu, c, s, here, there, p)) return; } else c.DiffAt = -1;
        if (p.Title != s.Title)
        {
            var theirs = new Stamp(p.Pt, p.Pb);
            if (!TheirsWins(theirs, c.Page) || p.Recipe.Length == 0) return;
            if (c.Page != theirs) { c.Page = theirs; c.PageTried = 0; }
            if (c.PageTried > Tries) { if (c.PageTried++ == Tries + 1) _log($"MCDU {cdu}: the pages differ ({s.Title} here, {p.Title} there) and could not be matched"); return; }
            c.PageTried++; string[] way = p.Recipe;
            if (c.PageTried == 2 && way.Length > 1 && !Scrolls(way[^1])) way = way[..^1];   // the whole way led elsewhere: his own Fenix may have dropped the last key
            c.Recipe = [.. way]; Heal(cdu, KeyRule.Safe(way), $"page {s.Title} -> {p.Title}, as the other pilot opened last"); _opening = true;
            return;
        }
        if (p.Recipe.Length > 0 && c.Page == new Stamp(p.Pt, p.Pb) && p.Pb != Id) c.Recipe = [.. p.Recipe];   // he knows the way to the page he opened
        foreach (var e in c.Edits.Values.Where(e => !e.Done && e.Title == s.Title))
        {
            if (s.Value(e.Lsk) == e.Line) { e.Done = true; continue; }
            if (e.Tried < Tries && Wipe(cdu, s)) return;
            if (e.Tried++ >= Tries) { e.Done = true; _log($"MCDU {cdu}: {e.Title} {e.Lsk} shows \"{s.Value(e.Lsk)}\", the other pilot has \"{e.Line}\": could not be matched"); continue; }
            Heal(cdu, Clear(s).Concat(TypeKeys(e.Text)).Append(e.Lsk), $"{e.Title} {e.Lsk}: typing \"{e.Text}\" again, as the other pilot entered last");
            return;
        }
        var pad = new Stamp(p.St, p.Sb);
        if (p.Scr != s.Scratch && TheirsWins(pad, c.Pad) && (p.Typed || p.Scr == "" && c.Buf != "" && s.Scratch == c.Buf))
        {
            if (c.Pad != pad) { c.Pad = pad; c.PadTried = 0; }
            if (c.PadTried < Tries && CanType(p.Scr) && Wipe(cdu, s)) return;
            if (c.PadTried++ >= Tries || !CanType(p.Scr)) return;
            Heal(cdu, Clear(s).Concat(TypeKeys(p.Scr)), $"scratchpad \"{s.Scratch}\" -> \"{p.Scr}\"");
        }
    }

    // The other pilot's changes that never arrived here are made again, one at a time. True: wait for the next
    // look.
    bool CheckRoute(int cdu, Cdu c, Screen s, Route here, string[] there, PState p)
    {
        // Their page was sent before their newest change: it says nothing about it yet.
        if (c.Theirs.Any(e => e.S.T > p.St)) return true;
        // Nothing was done over there since: the last change, or the one just before inserting the temporary
        // route.
        int n = c.Theirs.Count; RouteEdit? sure = n == 0 || c.Theirs[^1].S.T != p.St ? null
            : c.Theirs[^1].Edit.Kind != "T" ? c.Theirs[^1].Edit : n > 1 && c.Theirs[^1].S.T - c.Theirs[^2].S.T < 60000 ? c.Theirs[^2].Edit : null;
        var (what, edit, lsk) = here.Compare(there, p.Tm, [.. c.Theirs.Select(e => e.Edit)], sure);
        if (what == Route.Answer.Same) { c.Theirs.Clear(); c.Repeated = null; c.DiffAt = -1; return false; }
        if (what == Route.Answer.Repeat)
        {
            if (c.Repeated != edit) { c.Repeated = edit; c.Repeats = 0; }
            if (c.Repeats < Tries && edit!.Kind != "T" && Wipe(cdu, s)) return true;
            if (c.Repeats++ < Tries)
            {
                var keys = edit!.Kind == "T" ? [] : Clear(s).Concat(edit.Kind == "D" ? ["CLEAR"] : TypeKeys(edit.Text));
                var done = edit.Kind switch { "T" => "inserting the temporary route", "D" => $"clearing {(edit.AtDisc ? "the discontinuity" : edit.Text)} before {edit.Next}", _ => $"putting {edit.Text} before {edit.Next}" };
                c.RepeatAt = _now(); Heal(cdu, keys.Append(lsk), $"F-PLN: {done}, as the other pilot did last"); return true;
            }
        }
        // Only for the log: nothing here is sure enough to touch the route.
        var say = $"F-PLN differs: {string.Join(' ', here.All)}{(here.Tmpy ? " (TMPY)" : "")} here, {string.Join(' ', there)}{(p.Tm ? " (TMPY)" : "")} there";
        if (c.DiffAt < 0) c.DiffAt = _now(); else if (_now() - c.DiffAt > 6000 && c.DiffSaid != say) { c.DiffSaid = say; _log($"MCDU {cdu}: {say}"); }
        return here.Tmpy != p.Tm;   // a temporary route on one PC only is no other page: page keys would not change it
    }

    // ---------------------------------------------------------------- typing a value on a page that isn't open
    sealed class Trip { public int Cdu, Item, Stage, Next, Tidy; public bool Down; public string Value = "", Seen = "", Trans = ""; public long At, Began; }
    Trip? _visit; const int Unused = 8000, TripMax = 9000, ArrivalMax = 60000;
    bool Still(int ms) => !_sim.Busy && _keys.Count == 0 && !KeysMissing && _now() - _localKeyAt > ms && _c.All(c => _now() - c.KeyAt > ms);
    // Goes to the page of this value on the MCDU that was left alone the longest, types it, and opens the old page
    // again.
    bool Visit(int item, string value)
    {
        if (_visit != null || !Still(Unused)) return false;
        if (Fms.Listed(item) && _line.Newer(Data!.Decided(item)) && _c.Any(x => x.Now is { } o && (o.Route is { Tmpy: true } || o.Lines[11].Contains("INSERT")))) return false;   // a pilot is changing the plan
        // Only where the way back is known and nothing is half typed.
        int i = _c.Select((c, n) => (c, n)).Where(x => x.c.Now is { } s && (Fms.Listed(item) || s.Route is not { Tmpy: true }) && x.c.Recipe.Count > 0 && PageKeys.Contains(x.c.Recipe[0]) && (s.Scratch == "" || !Typed(s) && !Refused(s.Scratch)) && !s.Duplicates).OrderBy(x => x.c.KeyAt).Select(x => x.n).DefaultIfEmpty(-1).First();
        if (i < 0 || !Fms.Listed(item) && !CanType(value)) return false;
        _visit = new Trip { Cdu = i + 1, Item = item, Value = value, Began = _now() }; Go([Fms.Listed(item) ? "FPLN" : item == Fms.Landing ? "PERF" : "INIT"]); return true;
    }
    void Go(IEnumerable<string> keys) { foreach (var k in keys) _sim.Press(_visit!.Cdu, k, 80); _visit!.At = _now(); _c[_visit.Cdu - 1].KeyAt = _now(); }
    void StepVisit()
    {
        if (_visit is not { } v) return; var c = _c[v.Cdu - 1]; long now = _now();
        if (_sim.Busy) { v.At = c.KeyAt = now; return; }
        if (now - v.At < 900 || c.Now is not { } s) return;   // let the page come up
        if (Fms.Listed(v.Item)) { StepLists(v, s); return; }
        // Fenix refused it: its message goes away with one CLR, then the text itself.
        if (v.Stage == 1 && (Typed(s) || Refused(s.Scratch)) && v.Tidy++ < 3 && now - v.Began < TripMax) { Go(Clear(s)); return; }
        if (v.Stage == 1 || now - v.Began > TripMax) { Leave(stop: false, back: true); return; }
        if (v.Item == Fms.Landing)
        {
            if (s.Title.Contains("APPR") && s.Lines[6].Contains("LDG CONF") || s.Title.Contains("APPR") && s.Lines[7].Contains("CONF3")) { v.Stage = 1; Go([v.Value == "3" ? "LSK4R" : "LSK5R"]); }
            else if (s.Value("LSK6R").Contains("PHASE") && v.Next++ < 5) Go(["LSK6R"]); else if (v.Next > 0) Leave(stop: false, back: true);
            return;
        }
        var (lsk, label, text) = v.Item switch { Fms.FromTo => ("LSK1R", "FROM/TO", v.Value), Fms.Alternate => ("LSK2L", "ALTN", v.Value), _ => ("LSK6L", "CRZ FL", int.TryParse(v.Value, out var ft) ? (ft / 100).ToString() : "") };
        if (s.Title != "INIT" || !s.Lines[(lsk[3] - '1') * 2].Contains(label) || text == "") return;
        v.Stage = 1; Go([.. Typed(s) ? Clear(s) : [], .. TypeKeys(text), lsk]);   // typing goes over a notice by itself
    }
    // Chooses the other pilot's runway, approach and STAR, or his runway and SID, by name, and inserts them.
    void StepLists(Trip v, Screen s)
    {
        bool dep = v.Item == Fms.Dep; IChoice? want = dep ? Departure.Read(v.Value) : Arrival.Read(v.Value) is { } a ? v.Trans == "" ? a : a with { Trans = v.Trans } : null;
        if (v.Stage == 3 || _now() - v.Began > ArrivalMax || want == null) { Leave(stop: false, back: true); return; }
        if (v.Stage == 0)
        {
            if (s.Route is not { } plan) { Leave(stop: false, back: true); return; }
            // A temporary plan older than the arrival that counts was left behind. A newer one is a pilot's work:
            // later.
            if (plan.Tmpy && v.Next++ == 0 && !_line.Newer(Data!.Decided(v.Item))) { Go(["LSK6L!"]); return; }
            if (plan.Tmpy) { Data!.Later(v.Item); _visit = null; Heal(v.Cdu, KeyRule.Safe(_c[v.Cdu - 1].Recipe), $"a temporary flight plan is open: the {(dep ? "departure" : "arrival")} waits"); return; }
            if (dep ? !s.Title.Contains("FROM") : !s.Lines[10].Contains("DEST")) { Leave(stop: false, back: true); return; }
            v.Stage = 1; Go([dep ? "LSK1L" : "LSK6L~"]); return;
        }
        if (v.Stage == 1) { var next = dep ? "LSK1L" : "LSK1R"; if (s.Title.StartsWith("LAT REV") && s.Value(next).Contains(dep ? "DEPARTURE" : "ARRIVAL")) { v.Stage = 2; Go([next]); } else Leave(stop: false, back: true); return; }
        var key = want.Next(s); var seen = string.Concat(s.Lines);
        if (key == "ARROW_UP" && seen == v.Seen)   // the end of the list: once more the other way, a chosen name keeps the list where it was
        {
            if (!v.Down) { v.Down = true; v.Seen = ""; }
            else if (want is Arrival { Trans: not "" } b && (b with { Trans = "" }).Next(s) is "" or "LSK6R")
            {
                // The waypoint before his STAR is no transition here. Then none is chosen, and what is chosen so
                // far is inserted.
                v.Trans = b.Trans == Arrival.NoTrans ? "" : Arrival.NoTrans; if (v.Trans == "") v.Value = Arrival.NoEntry(v.Value); v.Down = false; v.Seen = ""; Data!.Enough(v.Item); StepLists(v, s); return;
            }
            else key = null;
        }
        if (key is null or "") { if (key != "") _log($"MCDU {v.Cdu}: {v.Value} is not in the lists here"); Leave(stop: false, back: true); return; }
        if (key != "ARROW_UP") { v.Down = false; v.Seen = ""; } else { v.Seen = seen; if (v.Down) key = "ARROW_DOWN"; }
        if (key == "LSK6R") v.Stage = 3; Go([key]);
    }
    void Leave(bool stop, bool back)
    {
        var v = _visit!; var c = _c[v.Cdu - 1]; if (stop) _sim.CancelQueued();
        if (v.Stage == 3 && (v.Item == Fms.Arr && c.Recipe is ["FPLN", "LSK6L", "LSK1R", ..] || v.Item == Fms.Dep && c.Recipe is ["FPLN", "LSK1L", "LSK1L", ..])) { c.Recipe = ["FPLN"]; c.PageTried = 0; }   // inserted: the choice is over
        if (Fms.Listed(v.Item)) Go(["FPLN", "LSK6L!", .. KeyRule.Safe(c.Recipe)]);
        else if (back) Go([.. c.Now is { } s && v.Stage == 1 && (Typed(s) || Refused(s.Scratch)) ? Clear(s) : [], .. c.Recipe]);
        _visit = null;
    }

    // ---------------------------------------------------------------- EFB clicks, open page and tab
    void Touch(int tab, Stamp s) { var t = _t[tab]; t.S = s; t.At = _now(); t.Tried = 0; }
    public void OnClick(int tab, string json)
    {
        var s = Next(); Data?.Used("", "", s); Touch(tab, s); if (!HasPeer) return;
        var m = new Msg { T = "K", N = ++_seq, C = 11 + tab, V = json, S = s.T }; _keys.Add((m, _now())); Send(m, true);
    }
    public void OnTouch(int tab) => Touch(tab, Next());
    public void OnWrite(string name, string value) { if (HasPeer) Send(new Msg { T = "G", Title = name, V = value }, true); }
    public void OnView(int tab, string route, string[] tabs, bool own) { var t = _t[tab]; t.Route = route; t.Tabs = tabs; t.Own = own; }
    void CheckTab(int i)
    {
        var t = _t[i]; long now = _now();
        if (t.Route == null || !HasPeer || now - t.At < Quiet || _keys.Count > 0) return;
        var key = $"{t.Route}|{string.Join('|', t.Tabs)}|{t.S}";
        if (key != t.Sent) { t.Sent = key; Send(new Msg { T = "R", C = i + 1, V = t.Route, Tab = t.Tabs, H = t.Own ? 1 : 0, S = t.S.T, By = t.S.By }); }
        if (t.Peer is not { } p || p.H == 1 || t.Own && t.S.By == Id) return;   // a pilot who opened Settings here stays there
        var tabs = p.Tab ?? []; var theirs = new Stamp(p.S, p.By ?? "");
        if (p.V == t.Route && tabs.All(t.Tabs.Contains) || !TheirsWins(theirs, t.S)) return;
        if (t.S != theirs) { t.S = theirs; t.Tried = 0; }
        if (t.Tried++ >= Tries) return;
        t.At = now; _log($"EFB {i + 1}: {(p.V == t.Route ? "tab" : "page " + p.V)}, as the other pilot opened last"); Efb?.Go(i, p.V!, tabs);
    }

    // ---------------------------------------------------------------- EFB fields
    static bool Default(string? v) => v is null or "" or "0" or "False" or "false" or "[]" or "null";
    static bool Same(string? a, string? b)
    {
        if (a == b || Default(a) && Default(b)) return true;
        return double.TryParse(a, CultureInfo.InvariantCulture, out var x) && double.TryParse(b, CultureInfo.InvariantCulture, out var y) && Math.Abs(x - y) < 0.51;
    }
    static string Hash(string? v) => Default(v) ? "0" : Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(v!)))[..8];

    public void OnFields(IReadOnlyDictionary<string, string?> r)
    {
        long now = _now(); Data?.Read(r);
        // Fenix restarted: everything went back to empty at once. That isn't a pilot's change.
        int lost = 0, had = 0;
        for (int i = 0; i < _f.Length; i++) if (r.TryGetValue(Fields[i].Name, out var v) && !Default(_f[i].Read)) { had++; if (Default(v)) lost++; }
        bool reset = _haveFields && had >= 3 && lost == had;
        if (reset) _log("EFB: Fenix was restarted, asking the other PC for the values");
        for (int i = 0; i < _f.Length; i++)
        {
            if (!r.TryGetValue(Fields[i].Name, out var v) || v == null) continue;
            var f = _f[i];
            if (!_haveFields || reset) { f.Read = f.Value = v; f.S = new(Default(v) ? 0 : 1, Id); f.Waiting = false; continue; }
            if (f.Waiting)
            {
                if (Same(v, f.Value)) { f.Waiting = false; f.Read = v; _log($"EFB: {Short(i)} is now the same as on the other PC"); }
                else if (now - f.WriteAt > 4000)
                {
                    if (f.Writes < 3) Apply(i);
                    else { f.Waiting = false; f.Read = v; _log($"EFB: Fenix did not accept {Short(i)}"); }
                }
                continue;
            }
            if (Same(v, f.Read)) continue;
            f.Read = f.Value = v; f.S = Next(); _log($"EFB: {Short(i)} changed here"); SendField(i);
        }
        _haveFields = true;
    }
    static string Short(int i) => Fields[i].Name[(Fields[i].Name.LastIndexOf('.') is var d && Fields[i].Name.EndsWith(".kg") ? Fields[i].Name.LastIndexOf('.', d - 1) + 1 : d + 1)..];
    void Apply(int i) { var f = _f[i]; f.Writes++; f.WriteAt = _now(); f.Waiting = true; _fenix.Write(Fields[i].Name, Fields[i].Type, f.Value ?? ""); }
    void SendField(int i)
    {
        var f = _f[i]; if (!HasPeer) return;
        f.SentAt = _now(); Send(new Msg { T = "V", K = Names.Lists.Value, I = i, S = f.S.T, By = f.S.By, V = f.Value });
    }
    // A long flight plan takes several seconds to travel: leave it time before sending it again.
    static long Travel(string? v) => 4000 + (v?.Length ?? 0) / 20;

    void OnField(Msg m)
    {
        if (!_haveFields || m.I < 0 || m.I >= _f.Length) return;
        var f = _f[m.I]; var s = new Stamp(m.S, m.By ?? m.Id); Seen(s.T);
        if (!s.Newer(f.S)) return;
        f.S = s; var v = m.V ?? "";
        if (Same(v, f.Read) && !f.Waiting) { f.Value = f.Read; return; }
        f.Value = v; f.Writes = 0; Apply(m.I);
    }
    readonly HashSet<string> _unlike = [];
    void OnTable(Msg m)
    {
        // Values travel by their place in the list: with another list on the other PC they would end up in the
        // wrong place.
        if (m.V != null && m.V != Names.Lists.Value) { if (_unlike.Add(m.Id)) _log("EFB: the other pilot's Extras file for the Fenix has other tablet values: they are not shared"); return; }
        if (!_haveFields || m.Tab == null) return;
        long now = _now();
        for (int i = 0; i < Math.Min(m.Tab.Length, _f.Length); i++)
        {
            var a = m.Tab[i].Split('|'); var s = new Stamp(long.Parse(a[0]), a[1]); var f = _f[i];
            if (Hash(f.Value) == a[2] || s == f.S) continue;
            if (s.Newer(f.S)) { if (now - f.AskedAt > 60000 || now - f.AskedAt > 4500 && a[3] == "0") { f.AskedAt = now; Send(new Msg { T = "W", To = m.Id, I = i }); } }
            else if (now - f.SentAt > Travel(f.Value)) SendField(i);
        }
    }

    // ---------------------------------------------------------------- messages and time
    public void OnMessage(string json)
    {
        Msg m; try { m = JsonSerializer.Deserialize<Msg>(json)!; } catch (JsonException) { return; }
        if (m.Id == Id || m.Id == "" || m.To != null && m.To != Id) return;
        if (!_peers.TryGetValue(m.Id, out var p))
        {
            _peers.Clear(); _wait.Clear(); _keys.Clear(); _entries.Clear(); foreach (var c in _c) { c.Peer = null; c.SentP = ""; c.Theirs.Clear(); } foreach (var x in _t) { x.Peer = null; x.Sent = ""; }
            _peers[m.Id] = p = new Peer(); _log("connected to the other pilot"); SendTable();
        }
        // Only a key and the table say how many keys came before. Taken from another message it was 0, and after a restart here
        // every key of the other pilot waited for those pressed before it.
        if (!p.Counted && m.T is "K" or "T") { p.Counted = true; p.Got = m.T == "K" ? m.N - 1 : m.N; }
        p.Heard = _now();
        switch (m.T)
        {
            case "K": OnKey(m); break;
            case "A": _keys.RemoveAll(k => k.M.N <= m.N); break;
            case "E":
                var e = new Edit { Title = m.Title!, Lsk = m.K!, Text = m.V!, Line = m.Line ?? "", S = new(m.S, m.Id) }; Seen(m.S); p.Need = Math.Max(p.Need, m.I);
                var c1 = _c[m.C - 1]; if (!c1.Edits.TryGetValue(e.Title + e.Lsk, out var old) || e.S.Newer(old.S)) c1.Edits[e.Title + e.Lsk] = e; break;
            case "F" when m.C is 1 or 2:
                Seen(m.S); p.Need = Math.Max(p.Need, m.I); if (!p.Entries.Add(m.S)) break; var l = _c[m.C - 1].Theirs; l.Add((new RouteEdit { Kind = m.K ?? "", Text = m.V ?? "", Prev = m.Title ?? "", Next = m.Line ?? "", AtDisc = m.H == 1, Pick = m.Tab is { Length: > 0 } ? m.Tab[0] : "" }, new(m.S, m.Id)));
                if (l.Count > 12) l.RemoveAt(0); break;
            case "P": _c[m.P!.C - 1].Peer = m.P; break;
            case "V" when !_unlike.Contains(m.Id) && (m.K == null || m.K == Names.Lists.Value): OnField(m); break;
            case "R": if (m.C is >= 1 and <= 3) _t[m.C - 1].Peer = m; break;
            case "G": if (m.Title != null && m.V != null) Efb?.PeerWrite(m.Title, m.V); break;
            case "W" when !_unlike.Contains(m.Id): if (_now() - _f[m.I].SentAt > Travel(_f[m.I].Value)) SendField(m.I); break;
            case "X": Seen(m.S); Pwr?.OnPeer(m.Id, new((m.C & 1) != 0, (m.C & 2) != 0, (m.C & 4) != 0, new(m.S, m.By ?? ""), m.I)); break;
            case "B": Seen(m.S); Brk?.OnPeer(m.Id, new(m.C & 3, (m.C & 4) != 0, (m.C & 8) != 0, m.H, new(m.S, m.By ?? ""), m.I)); break;
            case "U": foreach (var u in m.Tab ?? []) if (u.Split('|') is { Length: 2 } us) Seen(long.Parse(us[0])); Fcu?.OnState(m.Id, m.V ?? "", m.Tab ?? []); break;
            case "M" when m.V != null && m.Tab != null:
                var when = m.Tab.Select(x => x.Split('|')).Select(x => x.Length == 2 ? (T: long.Parse(x[0]), W: int.Parse(x[1])) : (T: 0L, W: 0)).ToArray(); foreach (var w in when) Seen(w.T);
                Data?.OnPeer(m.Id, new(m.K ?? "", m.V.Split(';'), [.. when.Select(w => w.T)], [.. when.Select(w => w.W)], m.I)); break;
            case "O": Opt?.OnMessage(m.Id, m.C, m.V ?? "{}"); break;
            case "T": OnTable(m); break;
        }
    }
    void SendTable()
    {
        _tableAt = _now();
        Send(new Msg { T = "T", V = Names.Lists.Value, N = _keys.Count > 0 ? _keys[0].M.N - 1 : _seq, Tab = _haveFields ? [.. _f.Select(f => $"{f.S.T}|{f.S.By ?? Id}|{Hash(f.Value)}|{((f.Value?.Length ?? 0) > 20000 ? 1 : 0)}")] : null });
    }
    public void Tick()
    {
        long now = _now();
        if (now - _tableAt >= TableEvery) SendTable();
        for (int i = 0; i < _keys.Count; i++)
            if (now - _keys[i].SentAt > 1000)
            {
                // A turn of a knob that could not arrive for long isn't made late: the comparison takes over.
                if (_keys[i].M is { C: FcuKey } late && _clock > 0 && Math.Max(_utc(), _clock) - late.S > 6000) late.I = 0;
                _keys[i] = (_keys[i].M, now); if (HasPeer) Send(_keys[i].M, true);
            }
        foreach (var e in _entries.Where(e => now >= e.At).ToArray()) { _entries.Remove(e); if (HasPeer) Send(e.M); }
        Pwr?.Tick(HasPeer); Brk?.Tick(HasPeer); Fcu?.Tick(HasPeer); StepVisit(); Data?.Tick(HasPeer, _visit == null && Still(Quiet)); CheckScreen(1); CheckScreen(2); for (int i = 0; i < 3; i++) CheckTab(i);
    }
}

static class SimExtra { public static void CancelQueuedHeal(this ISim s, ref bool healing) { if (healing) { s.CancelQueued(); healing = false; } } }

// Cuts messages into pieces that fit FS Copilot's 512-byte panel channel, and joins them again.
public sealed class Pipe(Action<string> post, Action<string> received)
{
    const int Piece = 330; const string Tag = "FENIXSYNC";
    readonly Queue<string> _urgent = new(), _slow = new(); readonly object _gate = new();
    readonly Dictionary<string, (string?[] Parts, long At)> _in = [];
    public int Waiting { get { lock (_gate) return _urgent.Count + _slow.Count; } }
    public void Send(string text, bool urgent)
    {
        using var ms = new MemoryStream();
        using (var z = new System.IO.Compression.BrotliStream(ms, System.IO.Compression.CompressionLevel.Optimal, true)) z.Write(Encoding.UTF8.GetBytes(text));
        // Only letters, digits, - and _: FS Copilot rewrites + and / into longer codes.
        var b = Convert.ToBase64String(ms.ToArray()).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        int parts = (b.Length + Piece - 1) / Piece;
        lock (_gate)
        {
            // The same text gets the same number, so a repeat fills in the pieces that were lost.
            var id = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(ms.ToArray()))[..12];
            for (int i = 0; i < parts; i++)
                (urgent ? _urgent : _slow).Enqueue($$"""{"type":"interact","instrument":"{{Tag}}","event":"{{i}}.{{parts}}","id":"{{id}}","value":"{{b.Substring(i * Piece, Math.Min(Piece, b.Length - i * Piece))}}"}""");
        }
    }
    // Call about every 30 ms: one piece each time.
    public void Pump() { string? s; lock (_gate) if (!_urgent.TryDequeue(out s) && !_slow.TryDequeue(out s)) return; post(s); }
    public void Receive(string raw, long now)
    {
        if (!raw.Contains(Tag)) return;
        try
        {
            using var d = JsonDocument.Parse(raw); var r = d.RootElement;
            if (r.GetProperty("instrument").GetString() != Tag) return;
            var e = r.GetProperty("event").GetString()!.Split('.'); int i = int.Parse(e[0]), n = int.Parse(e[1]); var id = r.GetProperty("id").GetString()!;
            if (n is < 1 or > 20000 || i < 0 || i >= n) return;
            foreach (var k in _in.Where(x => now - x.Value.At > 180000).Select(x => x.Key).ToList()) _in.Remove(k);
            if (!_in.TryGetValue(id, out var p) || p.Parts.Length != n) p = (new string?[n], now);
            p.Parts[i] = r.GetProperty("value").GetString(); _in[id] = (p.Parts, now);
            if (p.Parts.Any(x => x == null)) return;
            _in.Remove(id); var b = string.Concat(p.Parts).Replace('-', '+').Replace('_', '/'); b = b.PadRight((b.Length + 3) / 4 * 4, '=');
            using var z = new System.IO.Compression.BrotliStream(new MemoryStream(Convert.FromBase64String(b)), System.IO.Compression.CompressionMode.Decompress);
            using var o = new StreamReader(z, Encoding.UTF8); received(o.ReadToEnd());
        }
        catch (Exception x) when (x is JsonException or FormatException or InvalidDataException or KeyNotFoundException or InvalidOperationException) { }
    }
}

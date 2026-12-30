// Two pretend PCs, each with its own pretend Fenix, joined by a bad connection. No simulator needed.
using System.Text;

namespace FenixSync;

static class SelfTest
{
    static long T; static Random R = new(5);
    sealed class Pc : ISim, IFenix
    {
        public string Name = ""; public Engine E = null!; public Pipe P = null!; public Pc Other = null!; public double Loss; public bool Cut; public int DropKeys, Pressed;
        public readonly List<string> Log = []; readonly Queue<(int C, string K)> _jobs = new(); long _next; readonly List<(long At, string S)> _air = [];
        public string Page = "INIT", Pad = ""; public Dictionary<string, string> Val = new() { ["INIT5L"] = "---", ["INIT6L"] = "-----", ["PERF1L"] = "---" };
        public Dictionary<string, string?> F = Engine.Fields.ToDictionary(f => f.Name, f => (string?)(f.Type is "String" ? "" : f.Type == "Boolean" ? "False" : "0")).Concat(Fms.Names.Select(n => KeyValuePair.Create(n, (string?)(n.EndsWith("Phase") ? "PreFlight" : n.EndsWith("landing.flaps") ? "4" : n.EndsWith("origin") || n.EndsWith("destination") || n.EndsWith("alternate") ? "" : "0")))).ToDictionary(x => x.Key, x => x.Value); public string? Refuse; public int Writes, FmsWrites;
        // External power as in the Fenix: every press turns it over while ground power is plugged in, AVAIL goes
        // out when ON is lit.
        public bool Gpu = true, Ext, Lamp; public int Clicks, Role = -1, DropPwr, Auto; long _autoAt;
        PowerNow Pw => new(Clicks, Ext || Lamp, Gpu && !Ext || Lamp, Lamp);
        void Flip() { if (DropPwr > 0) { DropPwr--; return; } if (Gpu) Ext = !Ext; }
        public void Ext_() { Clicks++; Flip(); E.Pwr!.Read(Pw, false); Clicks++; E.Pwr!.Read(Pw, false); }
        public void Plug(bool on) { Gpu = on; if (!on) Ext = false; }
        public Glare Fcu_ = new();
        // What the flight computer holds, by the names the Fenix app gives it, and the MCDU pages that show it.
        public const string Fm = "aircraft.fms."; static readonly Dictionary<string, string> Cells = new() { ["PERF1L"] = "perf.takeOff.v1", ["PERF2L"] = "perf.takeOff.vr", ["PERF3L"] = "perf.takeOff.v2", ["PERF4R"] = "perf.takeOff.flexTemp", ["PERF2R"] = "perf.takeOff.shift", ["INIT2L"] = "alternate", ["INIT6L"] = "cruiseAlt" };
        public string D(string n) => F[Fm + n] ?? ""; public void Put(string n, string v) { F[Fm + n] = v; if (Cells.FirstOrDefault(c => c.Value == n).Key is { } k) Val[k] = v is "" or "0" ? "---" : n == "cruiseAlt" ? "FL" + v[..^2] : v; }
        public string Fms_ => string.Join(' ', Fms.Names.Select(n => F[n])); public bool RefuseFms;
        bool Cell(string id)
        {
            if (Pad == "" || !Cells.TryGetValue(id, out var n) && id != "INIT1R") return false;
            if (id == "INIT1R") { var ft = Pad.Split('/'); if (ft.Length != 2 || RefuseFms) { _refused = Pad; Pad = "NOT IN DATA BASE"; return true; } Put("origin", ft[0]); Put("destination", ft[1]); Put("alternate", ""); Pad = ""; return true; }
            if (id is "INIT2L" or "INIT6L" && (D("origin") == "" || Pad == "CLR") || RefuseFms) { _refused = Pad; Pad = "NOT ALLOWED"; return true; }
            if (Pad != "CLR" && id != "INIT2L" && (!Pad.Replace("FL", "").All(char.IsDigit) || Pad.Replace("FL", "").Length > 3)) { _refused = Pad; Pad = "NOT ALLOWED"; return true; }
            Put(n!, Pad == "CLR" ? n == "alternate" ? "" : "0" : id == "INIT6L" ? Pad.Replace("FL", "") + "00" : id == "INIT2L" ? Pad : Pad.TrimStart('0') is { Length: > 0 } digits ? digits : "0"); Pad = ""; return true;
        }
        static readonly string[] Phases = ["PERF", "CLB", "CRZ", "DES", "APPR"];
        // The autobrake as in the Fenix: a press on a lit button switches it off, another one changes over, MAX
        // only on the ground.
        public int Ab, AbClicks, AbDrop, AbAuto; public bool Hands, Fast, Air, Slow, AbPower = true, Slip; long _abAt = -9999;
        BrakeNow Bn => BrakeNow.From(AbPower && (Ab == 1 || Lamp), AbPower && (Ab == 2 || Lamp), AbPower && (Ab == 3 || Lamp), Lamp && !Slip, AbPower, !Air, Fast ? 90 : Slow ? 0 : 15, AbClicks);
        void AbPress(int k) { AbClicks++; if (AbDrop > 0) { AbDrop--; return; } if (AbPower && !(k == 3 && Air) && !(k < 3 && Slow && Ab != k)) Ab = Ab == k ? 0 : k; }
        public void AbHand(int k) { AbPress(k); E.Brk!.Read(Bn, false); AbClicks++; E.Brk!.Read(Bn, false); }
        public void AbSee() => E.Brk!.Read(Bn, T - _abAt < 1500);
        void AbOwn(int k) { AbAuto++; AbPress(k); AbClicks++; _abAt = T; }
        Action<int, string, int>? _lk; public Action<int, string, int>? LocalKey { set => _lk = value; } public bool Busy => _jobs.Count > 0;
        public void Press(int c, string k, int h) => _jobs.Enqueue((c, k)); public void CancelQueued() => _jobs.Clear();
        public void Write(string n, string t, string v) { if (Fms.Writable(n) != null) { FmsWrites++; if (n != Refuse) Put(n[Fm.Length..], v); return; } Writes++; if (n != Refuse) F[n] = v; }
        public void Boot() { E = new Engine($"{T:x8}-{Name}", this, this, (s, u) => P.Send(s, u), s => Log.Add($"{T / 1000.0:0.0} {s}"), () => T, () => T + (Name == "B" ? 90000 : 0)); E.NewBrake(AbOwn, () => Role, () => Hands); E.NewFms(() => Role); E.NewPower(() => { Auto++; Clicks += 2; Flip(); _autoAt = T; }, () => Role); Fcu_.F = E.NewFcu(Fcu_.Turn, () => Role); }
        public void Post(string s) { if (Encoding.ASCII.GetByteCount(s) >= 511) throw new Exception("message too long"); if (Cut || Other.Cut || R.NextDouble() < Loss) return; Other._air.Add((T + 60 + R.Next(60), s)); }
        // The F-PLN page as the Fenix does it: a change opens a TMPY route, which 6R inserts, the page scrolls to
        // the change.
        public List<string> Fpl = ["LFPG", "=DISC", "EGLL"]; public bool Tmpy; public int Top;
        // The arrival, in the plan and in the temporary one: approach, VIA and STAR as the page shows them.
        public sealed record Arv(string Appr, string Via, string Star, string Ent = ""); public Arv Act = new("------", "------", "------"); Arv? _sel; bool _stars; public int Picks, Erased; public bool BigDb, NoList;
        void Sel(Arv a) { _sel = a; Tmpy = true; }
        // The departure page: four lines, runways or SIDs on the left, the transitions of the chosen SID on the
        // right.
        public sealed record Dpt(string Rwy, string Sid, string Trans); public Dpt Dep = new("---", "------", "------"); Dpt? _dsel; bool _sids; public string[] Entries = ["NO TRANS", "BURGL", "FRASR"];
        void SelD(Dpt d) { _dsel = d; Tmpy = true; }
        void Insert() { if (_dsel is { } d && Dep.Rwy != "---" && d.Rwy != Dep.Rwy) foreach (var v in new[] { "v1", "vr", "v2" }) Put("perf.takeOff." + v, "0");
            Act = _sel ?? Act; Dep = _dsel ?? Dep; _sel = null; _dsel = null; Tmpy = false; }
        static string[] SidsOf(string rwy) { var x = rwy.StartsWith("14") ? "A" : "B"; return [$"AMOL7{x}", $"FINO7{x}", $"FIST7{x}", "SFO5", $"GAUD7{x}", $"LACO7{x}", "TRUKN2", "NO SID"]; }
        string[] Left => _sids ? SidsOf((_dsel ?? Dep).Rwy) : ["14L", "14R", "32L", "32R"]; string[] Right => _sids && (_dsel ?? Dep).Sid == "TRUKN2" ? ["NO TRANS", "DEDHD", "GRTFL", "MOGEE", "ORRCA"] : [];
        void DepKey(string k)
        {
            var h = _dsel ?? Dep; int at = Top + (k.StartsWith("LSK") ? k[3] - '2' : 0);
            if (k is "ARROW_RIGHT" or "ARROW_LEFT") { _sids = !_sids; Top = 0; } else if (k == "ARROW_UP") Top = Math.Min(Top + 1, Math.Max(0, Math.Max(Left.Length, Right.Length) - 2)); else if (k == "ARROW_DOWN") Top = Math.Max(0, Top - 1);
            else if (k == "LSK6L") { Page = _dsel == null ? "LREV LFPG" : "FPLN"; Top = 0; } else if (k == "LSK6R") { if (_dsel != null) { Insert(); Page = "FPLN"; Top = 0; } }
            else if (at < Top) { } else if (k[4] == 'R') { if (Right.ElementAtOrDefault(at) is { } r) SelD(h with { Trans = r == "NO TRANS" ? "NONE" : r }); }
            else if (Left.ElementAtOrDefault(at) is { } l) { if (!_sids) { if (l != h.Rwy) { Picks++; SelD(new(l, "------", "NONE")); _sids = true; Top = 0; } } else if ((l == "NO SID" ? "NONE" : l) != h.Sid) { Picks++; SelD(new(h.Rwy, l == "NO SID" ? "NONE" : l, "NONE")); } }
        }
        string Out => Dep.Rwy == "---" ? D("origin") : $"{D("origin")}/{Dep.Rwy} {(Dep.Sid is "NONE" or "------" ? D("origin") : Dep.Sid + (Dep.Trans == "NONE" ? "" : "." + Dep.Trans) + " RIBOU")}";
        string[] List => Page == "VIAS" ? ["ADIMO"] : _stars ? ["NO STAR", "AFRI8S", "ASPE8S", "LMB8S", "NARA8S", "ORBI8S"] : NoList ? ["ILS14R-Y"] : ["ILS14L-Y", "ILS14L-Z", "ILS14R-Y", "RNV14R", "VOR32L", "17R", "35R"];
        public string Real { get { if (Act.Appr[0] == '-') return $"{Out} {D("destination")}"; string a = Act.Appr.Replace("ILS", "I").Replace("RNAV", "R").Replace("RNV", "R").Replace("VOR", "D").Replace("-", ""); return $"{Out} {(Act.Star is "NONE" or "------" ? "" : (Act.Ent is "" or "NONE" ? "" : "DCT " + Act.Ent + " ") + Act.Star + " ")}{D("destination")}/{a}{(Act.Via is "NONE" or "------" ? "" : "." + Act.Via)}"; } }
        public string Rt => string.Join(' ', Fpl) + (Tmpy ? " TMPY" : "");
        IEnumerable<string> Shown => Fpl.Concat(["=END", "=END"]).Skip(Top).Take(6);
        void RouteKey(string k)
        {
            if (k == "LSK6R") { if (Tmpy) Tmpy = false; else Page = "VREV"; return; }
            int i = Top + k[3] - '1'; if (k[4] != 'L' || i >= Fpl.Count || Pad == "" || k == "LSK6L") return;
            if (Pad == "CLR") { if (Fpl[i] == "=DISC" || Fpl[i + 1] == "=DISC" && Fpl[i - 1] != "=DISC") Fpl.RemoveAt(i); else if (Fpl[i + 1] == "=DISC") Fpl.RemoveRange(i, 2); else Fpl[i] = "=DISC"; }
            else if (Fpl[i] == "=DISC") { Fpl.Insert(i, Pad); Top = Math.Max(0, i - 1); } else { Fpl.InsertRange(i, [Pad, "=DISC"]); Top = Math.Max(0, i - 1); }
            Pad = ""; Tmpy = true;
        }
        const string Dups = "*BIG    64N/146W  114.90|*BIG    51N/000E  115.10|*BIG    40N/027E  116.90"; string _dupKey = "", _refused = ""; public string Note = ""; public string Chosen = "";
        string[] FplLines()
        {
            var l = Enumerable.Repeat(new string(' ', 24), 12).ToArray(); int i = 0; l[0] = Air ? "         UTC  SPD/ALT   " : "        TIME  SPD/ALT   ";
            foreach (var w in Shown) l[i++ * 2 + 1] = w == "=DISC" ? "---F-PLN DISCONTINUITY--" : w == "=END" ? "------END OF F-PLN------" : $"c{w,-7} {T / 60000 % 60:0000}  ---/ -----w";
            l[10] = Tmpy ? " TMPY              TMPY  " : " DEST   TIME  DIST  EFOB"; l[11] = Tmpy ? "aERASE           INSERT*w" : "EGLL    ----  ---- -----"; return l;
        }
        void Do(string k)
        {
            if (DropKeys > 0) { DropKeys--; return; }
            if (Page == "DUP") { int d = k.StartsWith("LSK") && k[4] == 'L' ? k[3] - '1' : 9; if (d < 3) { Chosen = Dups.Split('|')[d]; Page = "FPLN"; RouteKey(_dupKey); } return; }
            if (Page == "FPLN" && Pad == "BIG" && k is "LSK3L" or "LSK2L") { Page = "DUP"; _dupKey = k; return; }
            // From the flight plan a line key without text opens LAT REV on the left, VERT REV on the right, 6L is
            // the destination.
            if (Page == "FPLN" && Pad == "" && (!Tmpy && k.StartsWith("LSK") && k != "LSK6R" || Top == 0 && k == "LSK1L")) { Page = k[4] == 'R' ? "VREV" : k == "LSK6L" ? "LREV EGLL" : $"LREV {Fpl.Skip(Top).ElementAtOrDefault(k[3] - '1')}"; return; }
            if (Page == "LREV EGLL" && k == "LSK1R") { Page = "ARR"; Top = 0; _stars = false; return; }
            if (Page == "LREV LFPG" && k == "LSK1L") { Page = "DEP"; Top = 0; _sids = false; return; }
            if (Page == "DEP" && (k.StartsWith("LSK") || k.StartsWith("ARROW"))) { DepKey(k); return; }
            if (Page == "FPLN" && k == "LSK6L" && Pad == "" && (_sel != null || _dsel != null)) { Tmpy = false; _sel = null; _dsel = null; Erased++; return; }
            if ((Page is "ARR" or "VIAS") && (k.StartsWith("LSK") || k.StartsWith("ARROW")))
            {
                var h = _sel ?? Act; int row = k.StartsWith("LSK") ? k[3] - '0' : 0; var pick = row is >= 3 and <= 5 && k[4] == 'L' ? List.ElementAtOrDefault(Top + row - 3) : null;
                if (Page == "VIAS") { if (k == "LSK6L") Page = "ARR"; else if (k == "LSK2L" || pick != null) Sel(h with { Via = k == "LSK2L" ? "NONE" : pick! }); return; }
                if (_stars && row is >= 3 and <= 5 && k[4] == 'R') { if (h.Star is not ("NONE" or "------") && Entries.ElementAtOrDefault(Top + row - 3) is { } e) Sel(h with { Ent = e == "NO TRANS" ? "NONE" : e }); }
                else if (k == "LSK2L") { Page = "VIAS"; Top = 0; } else if (k is "ARROW_RIGHT" or "ARROW_LEFT") { _stars = !_stars; Top = 0; } else if (k == "ARROW_UP") Top = Math.Min(Top + 1, List.Length); else if (k == "ARROW_DOWN") Top = Math.Max(0, Top - 1);
                else if (k == "LSK6L") { Page = _sel == null ? "LREV EGLL" : "FPLN"; Top = 0; }
                else if (k == "LSK6R" && _sel != null) { Insert(); Page = "FPLN"; Top = 0; }
                else if (pick != null && !_stars && pick != h.Appr) { Picks++; Sel(new(pick, "------", BigDb ? "NARA8S" : "------")); _stars = true; Top = 0; }
                else if (pick != null && _stars && pick != h.Star) { Picks++; Sel(h with { Ent = "", Star = pick == "NO STAR" ? "NONE" : pick, Via = h.Appr.StartsWith("RNV") && pick != "NO STAR" ? "ADIMO" : "NONE" }); if (h.Appr.StartsWith("VOR") && pick == "NO STAR") { Page = "VIAS"; Top = 0; } }
                return;
            }
            if (Page == "FPLN" && k == "LSK6R" && (_sel != null || _dsel != null)) { Insert(); return; }
            if (Page == "FPLN" && k.StartsWith("LSK")) { RouteKey(k); return; }
            if (Page == "FPLN" && k == "ARROW_UP") { Top = Math.Min(Top + 1, Fpl.Count - 1); return; }
            if (Page == "FPLN" && k == "ARROW_DOWN") { Top = Math.Max(0, Top - 1); return; }
            if (k == "FPLN") Top = 0;
            if (Page == "INIT" && k == "ARROW_RIGHT") { Page = "FUEL PRED"; return; }
            if (k is "INIT" or "PERF" or "FPLN") Page = k;
            else if (k == "LSK6R" && Pad == "" && Array.IndexOf(Phases, Page) is >= 0 and < 4 and var ph) Page = Phases[ph + 1];
            else if (Page == "APPR" && k is "LSK4R" or "LSK5R") Put("perf.landing.flaps", k == "LSK4R" ? "3" : "4");
            else if (k.StartsWith("LSK") && Cell(Page + k[3..])) { }
            else if (k.StartsWith("LSK")) { var id = Page + k[3..]; if (Pad != "" && Val.ContainsKey(id)) { Val[id] = Pad == "CLR" ? "---" : Pad; Pad = ""; } }
            else if (k == "CLEAR" && Pad == "" && Note != "") Note = ""; else if (k == "CLEAR") Pad = Pad == "" ? "CLR" : Pad.StartsWith("NOT ") ? _refused : Pad == "CLR" ? "" : Pad[..^1];
            else Pad = (Pad.StartsWith("NOT ") ? _refused : Pad) + k switch { "DOT" => ".", "SLASH" => "/", "SPACE" => " ", "MINUS" => "-", _ => k };
        }
        public void Key(string keys) { foreach (var k in keys.Split(' ')) { Do(k); _lk!(1, k, 90); Run(250); } }
        string Xml()
        {
            var l = Enumerable.Repeat(new string(' ', 24), 12).ToArray(); if (Page != "FPLN") for (int r = 1; r <= 6; r++) if (Val.TryGetValue(Page + r + "L", out var v)) l[r * 2 - 1] = "c" + v.PadRight(24) + "w";
            if (Page == "LREV LFPG") l[1] = "<DEPARTURE     FIX INFO>"; if (Page == "DEP")
            {
                var h = _dsel ?? Dep; l[0] = " RWY      SID     TRANS "; l[1] = $"{h.Rwy,-8}{h.Sid,-10}{h.Trans,6}"; l[2] = _sids ? "SIDS   AVAILABLE   TRANS" : "   AVAILABLE RUNWAYS    ";
                for (int i = 0; i < 4; i++) l[3 + i * 2] = (Left.ElementAtOrDefault(Top + i) is { } n ? (n == h.Rwy || n == h.Sid ? " " : "£") + n : "").PadRight(12) + (!_sids ? "025M CRS141 " : Right.ElementAtOrDefault(Top + i) is { } r ? (r + (r == h.Trans ? " " : "¢")).PadLeft(12) : new string(' ', 12));
                l[11] = _dsel != null ? "<F-PLN           INSERT*" : "<RETURN                 ";
                return $"<root><title>{(_dsel != null ? "y" : "")}DEPARTURE  sFROMl gLFBOw ¤¥</title>{string.Concat(l.Select(x => $"<line>{x}</line>"))}<scratchpad></scratchpad></root>";
            }
            if (Page == "LREV EGLL") l[1] = $"{"ARRIVAL>",24}"; if (Page is "ARR" or "VIAS")
            {
                var h = _sel ?? Act; l[1] = $"{h.Appr.Replace("RNV", "RNAV"),-10}{h.Via,-8}{h.Star}"; l[3] = Page == "VIAS" ? $"{(h.Via == "NONE" ? " " : "£")}NO VIA".PadRight(24) : $"{"<VIAS",-18}{(h.Ent == "" ? "------" : h.Ent),6}"; l[4] = Page == "VIAS" ? "" : _stars ? "STARS  AVAILABLE   TRANS" : "APPR   AVAILABLE        ";
                for (int i = 0; i < 3; i++) if (List.ElementAtOrDefault(Top + i) is { } n) l[5 + i * 2] = $"{(n == h.Appr || n == h.Star ? " " : "£")}{n,-10}{(_stars ? h.Star is "NONE" or "------" ? "" : ((Entries.ElementAtOrDefault(Top + i) ?? "") + (Entries.ElementAtOrDefault(Top + i) == h.Ent ? " " : "¢")).PadLeft(13) : " 3025M  CRS141")}".PadRight(24)[..24];
                l[11] = _sel != null && Page == "ARR" ? "<F-PLN           INSERT*" : "<RETURN                 ";
            }
            if (Page == "INIT") { l[0] = "sCO RTE         FROM/TO"; l[1] = $"c{(D("origin") == "" ? "    /" : D("origin") + "/" + D("destination")),24}w"; l[2] = "sALTN/CO RTE"; l[10] = "sCRZ FL/TEMP"; }
            if (Array.IndexOf(Phases, Page) is >= 0 and < 4) l[11] = $"{"PHASE>",24}"; if (Page == "APPR") { l[6] = $"{"LDG CONF",24}"; l[7] = $"{(D("perf.landing.flaps") == "4" ? "CONF3*" : "CONF3"),24}"; l[9] = $"{(D("perf.landing.flaps") == "4" ? "FULL" : "FULL*"),24}"; }
            if (Page == "FPLN") return $"<root><title> {(Tmpy ? "yTMPYw" : Top == 0 ? "sFROM" : "     ")}   \u00a4\u00a5</title>{string.Concat(FplLines().Select(x => $"<line>{x}</line>"))}<scratchpad>w{Pad,-22}\u00a2\u00a3</scratchpad></root>";
            if (Page == "DUP") return $"<root><title>    DUPLICATE NAMES</title>{string.Concat(Enumerable.Range(0, 12).Select(i => $"<line>{(i % 2 == 1 && i < 6 ? Dups.Split('|')[i / 2] : "-----NM")}</line>"))}<scratchpad></scratchpad></root>";
            if (Page is "ARR" or "VIAS") return $"<root><title>{(Page == "ARR" ? "ARRIVAL sTOl gEGLL" : "yAPPROACH VIASw")}</title>{string.Concat(l.Select(x => $"<line>{x}</line>"))}<scratchpad></scratchpad></root>";
            return $"<root><title>  g{(Page == "PERF" ? "TAKE OFF" : Page == "APPR" ? "DEST     APPR" : Page.StartsWith("LREV") ? "LAT REV sFROMl g" + Page[5..] : Page == "FPLN" ? "F-PLN" : Page)}  </title>{string.Concat(l.Select(x => $"<line>{x}</line>"))}<scratchpad>{(Pad == "" && Note != "" ? "a" + Note : "w" + Pad)}</scratchpad></root>";
        }
        long _d, _f, _p;
        public void Step()
        {
            foreach (var a in _air.Where(a => a.At <= T).ToList()) { _air.Remove(a); P.Receive(a.S, T); }
            if (_jobs.Count > 0 && T >= _next) { var (c, spec) = _jobs.Dequeue(); var (k, rule) = KeyRule.Split(spec); _next = T + (k.StartsWith("LSK") || k.StartsWith("ARROW") || Names.All.McduPageKeys.Contains(k) ? 300 : 140); if (KeyRule.Allows(k, rule, Xml())) { Pressed++; Do(k); } else if (rule != "!") { Log.Add($"{T / 1000.0:0.0} {spec} left out"); _jobs.Clear(); } }
            if (T - _d >= 200) { _d = T; E.OnDisplay(1, Xml()); } if (T - _f >= 1500) { _f = T; F[Fm + "route"] = Real; E.OnFields(new Dictionary<string, string?>(F)); }
            E.Pwr!.Read(Pw, T - _autoAt < 1500 && _autoAt > 0);
            AbSee(); Fcu_.Step();
            if (T - _p >= 30) { _p = T; P.Pump(); } E.Tick();
        }
    }
    // A pretend FCU, as measured in the real one: a knob step is one step, a pull adds 1 and a push takes 1,
    // buttons work on odd counts.
    sealed class Glare
    {
        public Fcu F = null!; public double[] C = new double[15]; public int Spd = 100, Hdg, Alt = 100, Vs, Q1 = 1013, Q2 = 1013, Auto, Lose; public bool Mach, Trk, Std1, Std2, SpdMan, HdgMan, Loc, Route = true, Power = true; public string Did = "";
        readonly FcuHands _h; long _frame; public Glare() { C[Fcu.CScale] = 1; _h = new((c, v) => { Auto++; Move(c, v); }); }
        public void Turn(int c, int d) => _h.Add(c, d);
        public string All => /* what the pilot sees: dashes hide a number */ $"{(SpdMan ? "---" : Spd)} {(HdgMan ? "---" : Hdg)} {Alt} {Vs} {(Std1 ? "Std" : Q1)} {(Std2 ? "Std" : Q2)} {(Mach ? "M" : "")}{(Trk ? "T" : "")}{(Std1 ? "S1" : "")}{(Std2 ? "S2" : "")}{(SpdMan ? "sm" : "")}{(HdgMan ? "hm" : "")}{C[Fcu.CScale]}";
        void Move(int c, double v)
        {
            int d = (int)(v - C[c]); C[c] = v; if (Lose > 0) { Lose--; return; }
            switch (c)
            {
                case 0: Spd = Math.Clamp(Spd + d, 10, 399); break; case 1: Hdg = ((Hdg + d) % 360 + 360) % 360; break; case 3: Vs += d * 100; break; case 4: if (!Std1) Q1 += d; break; case 5: if (!Std2) Q2 += d; break;
                case 2: int st = C[Fcu.CScale] == 1 ? 1000 : 100; if (d != 0) Alt = Math.Clamp(d > 0 ? Alt / st * st + d * st : (Alt + st - 1) / st * st + d * st, 100, 49000); break;
                case 6: if (d != 0) { SpdMan = d < 0; Did += d < 0 ? "s-" : "s+"; } break; case 7: if (d != 0) { HdgMan = d < 0 && Route; Did += d < 0 ? "h-" : "h+"; } break; case 8: Did += d < 0 ? "a-" : "a+"; break; case 9: Did += d < 0 ? "v-" : "v+"; break;
                case 10: if (d != 0) Std1 = d > 0; break; case 11: if (d != 0) Std2 = d > 0; break;
                case 12: if (((int)v & 1) != 0) Mach = !Mach; break; case 13: if (((int)v & 1) != 0) Trk = !Trk; break;
            }
        }
        public void See() => F.Read(new FcuNow([.. C], [Spd, Hdg, Alt, Vs, Q1, Q1 * .02953, Q2, Q2 * .02953], [Power, SpdMan, HdgMan, false, Mach, Trk, false, false, Std1, Std2, SpdMan, HdgMan, Loc, false]));
        public void Hand(int c, int d)   // the pilot's own mouse
        {
            if (Fcu.Controls[c].Kind == Fcu.Kind.Button) { Move(c, C[c] + 1); See(); Run(80); Move(c, C[c] + 1); See(); return; }
            if (c == Fcu.CScale) { Move(c, d); See(); return; }
            for (int i = 0; i < Math.Abs(d); i++) { Move(c, C[c] + Math.Sign(d)); See(); Run(30); }
        }
        public void Step() { _frame++; _h.Step(C, _frame, T); See(); }
    }
    static void FcuTest()
    {
        Glare a() => A.Fcu_; Glare b() => B.Fcu_; bool Eq() => a().All == b().All; string W() => $" [{a().All} / {b().All}]"; int Autos() => a().Auto + b().Auto; int n;
        void Start(double loss = 0) => Two(loss, () => { A.Role = 1; B.Role = 0; });
        Start(); a().Hand(0, 25); a().Hand(1, -30); a().Hand(2, 12); a().Hand(3, 5); a().Hand(4, -9); Run(1500); Check("FCU: every knob arrives as clicks" + W(), Eq() && b().Hdg == 330 && b().Alt == 12000); n = Autos(); Run(60000); Check("FCU: then nothing more is turned", n == Autos() && a().Auto == 0);
        Two(0, () => { A.Role = 1; B.Role = 0; for (int i = 0; i < 12; i++) b().C[i] = 7; b().C[12] = b().C[13] = 6; }); a().Hand(7, 1); a().Hand(6, 1); a().Hand(8, 1); a().Hand(9, 1); a().Hand(10, 1); a().Hand(0, 3); a().Hand(12, 1); a().Hand(13, 1); Run(3000);
        Check("FCU: other counts at the start: a pull stays a pull" + W(), Eq() && b().Did == "h+s+a+v+" && b().Std1 && b().Mach && b().Trk && b().Spd == 103);
        Start(); a().Hand(7, -1); a().Hand(8, -1); Run(1000); b().Hand(7, 1); Run(1500); Check("FCU: managed, then the other pilot pulls" + W(), Eq() && b().Did == "h-a-h+" && a().Did == "h-a-h+");
        Start(); b().Lose = 1; a().Hand(1, 9); Run(9000); Check("FCU: a lost turn is made good on the PC that lost it" + W(), Eq() && a().Hdg == 9 && a().Auto == 0);
        Start(); b().Hand(0, 40); Run(500); b().Hand(0, 5); a().Lose = 0; a().Spd = 120; a().See(); Run(12000); Check("FCU: the guest who touched it last decides" + W(), Eq() && a().Spd == 145);
        Two(0, () => { A.Role = 1; B.Role = 0; a().Spd = 250; a().Hdg = 355; a().Alt = 35000; a().Q1 = 1002; a().Std2 = true; b().Hdg = 4; b().Alt = 3100; b().Mach = true; b().Trk = true; }); Run(60000); Check("FCU: all different at the start: the maker of the session decides" + W(), Eq() && a().Spd == 250 && a().Alt == 35000 && a().Auto == 0);
        Two(0, () => { A.Role = 0; B.Role = 1; b().Alt = 4300; a().Alt = 10000; }); Run(25000); Check("FCU: altitude in hundreds with the knob on 1000" + W(), Eq() && a().Alt == 4300 && a().C[Fcu.CScale] == 1 && b().Auto == 0);
        Two(0, () => { A.Role = 1; B.Role = 0; a().HdgMan = true; b().Route = false; }); Run(90000); Check("FCU: no route there: managed heading is tried 3 times, then left", b().Did == "h-h-h-" && a().HdgMan && a().Auto == 0 && B.Log.Count(l => l.Contains("stays")) == 1);
        Two(0, () => { A.Role = 1; B.Role = 0; b().HdgMan = true; a().Hdg = 90; }); Run(40000); Check("FCU: managed on one PC only (left bank): pulled, then the same heading" + W(), Eq() && b().Hdg == 90 && a().Auto == 0);
        Two(0, () => { A.Role = 1; B.Role = 0; a().Loc = true; a().Hdg = 90; b().HdgMan = true; }); Run(40000); Check("FCU: heading left alone while LOC is on", Autos() == 0);
        Two(0, () => { A.Role = 1; B.Role = 0; a().Spd = 200; b().Power = false; }); Run(20000); Check("FCU: no power there, nothing is turned", Autos() == 0); b().Power = true; Run(10000); Check("FCU: power back, then it follows" + W(), Eq() && b().Spd == 200);
        Start(); a().Hand(0, 10); b().Hand(0, -4); a().Hand(1, 5); b().Hand(1, 7); Run(15000); Check("FCU: both turn at once: same in the end" + W(), Eq());
        Start(); a().Hand(0, 5); Run(3000); A.Cut = true; Run(3000); a().Hand(1, 20); Run(8000); b().Hand(1, 50); b().Hand(0, 5); Run(30000); A.Cut = false; Run(30000); Check("FCU: turned on both while disconnected, the later one wins" + W(), Eq() && a().Hdg == 50 && a().Spd == 110);
        Start(); a().Hand(1, 3); a().Hand(6, 1); Run(2000); a().C[0] = 80; a().Spd = 180; a().See(); Run(1500); Check("FCU: a hardware knob that jumps 80 steps" + W(), Eq() && b().Spd == 180); n = Autos(); for (int i = 0; i < 14; i++) a().C[i] = 0; a().See(); Run(9000); Check("FCU: counts back at 0 after a reload are no turns" + W(), Eq() && n == Autos());
        Start(.3); a().Hand(0, 25); a().Hand(7, 1); a().Hand(13, 1); b().Hand(2, 4); Run(30000); Check("FCU: 30% of messages lost" + W(), Eq() && a().Spd == 125 && a().Alt == 4000 && a().Trk);
        for (int k = 0, bad = 0; k < 40; k++)
        {
            Two(k % 4 * .1, () => { A.Role = R.Next(2); B.Role = 1 - A.Role; foreach (var g in new[] { a(), b() }) { g.Spd = 100 + R.Next(200); g.Hdg = R.Next(360); g.Alt = 100 * (1 + R.Next(300)); g.Trk = R.Next(2) == 0; g.Std1 = R.Next(2) == 0; g.HdgMan = R.Next(3) == 0; for (int i = 0; i < 12; i++) g.C[i] = R.Next(-9, 9); } });
            for (int i = R.Next(12); i > 0; i--) { var g = R.Next(2) == 0 ? a() : b(); int c = R.Next(15); g.Hand(c, c == Fcu.CScale ? R.Next(2) : Fcu.Controls[c].Kind == Fcu.Kind.Knob ? R.Next(-12, 13) : R.Next(2) * 2 - 1); if (R.Next(4) == 0) (R.Next(2) == 0 ? a() : b()).Lose = 1; Run(R.Next(3000)); }
            Run(100000); if (!Eq()) { bad++; Console.WriteLine("   " + W()); } if (k == 39) Check($"FCU: 40 random sessions end the same ({bad} did not)", bad == 0);
        }
    }
    static Pc A = null!, B = null!;
    static void Run(int ms) { for (long e = T + ms; T < e; T += 10) { A.Step(); B.Step(); } }
    static void Two(double loss = 0, Action? before = null) { T += 1_000_000; A = new() { Name = "A", Loss = loss }; B = new() { Name = "B", Loss = loss }; A.Other = B; B.Other = A; foreach (var p in new[] { A, B }) { var q = p; p.P = new(p.Post, m => q.E.OnMessage(m)); p.Boot(); T += 500; } before?.Invoke(); Run(12000); }
    sealed class Set(string own) : ISettings
    {
        public Dictionary<string, Setting> V = new() { ["weight_unit"] = new("Kilograms", "Livery"), ["refuel_rate_type"] = new("Fast", "UserFile"), ["tpis_enabled"] = new("False", "Internal"), [Options.Sb] = new(own, own == "" ? "Internal" : "UserFile") };
        public string? Disk; public bool Dead; public int Writes; public Options O = null!; readonly Dictionary<string, string> _def = new() { ["weight_unit"] = "Kilograms", ["tpis_enabled"] = "False", ["refuel_rate_type"] = "Realistic", [Options.Sb] = "" };
        void ISettings.Set(string k, string v) { Writes++; if (!Dead) V[k] = new(v, "UserFile"); }
        void ISettings.Default(string k) { Writes++; if (!Dead) V[k] = new(_def[k], k == "weight_unit" ? "Livery" : "Internal"); }
    }
    static void OptionsTest()
    {
        long t = 0; bool peer = true, ground = true, aMaster = true; string typed = "";
        var a = new Set("aaa"); var b = new Set("bbb"); var log = new List<string>();
        void Boot(Set s, string id, Set o, Func<string> sb, Func<int>? role = null) => s.O = new Options(s, () => s.Disk, x => s.Disk = x, sb, (r, j) => { if (peer) o.O?.OnMessage(id, r, j); }, log.Add, () => t, id, role);
        void Go(int sec) { for (int i = 0; i < sec; i++) { t += 1000; a.O.Step(a.V, peer, aMaster, ground); b.O.Step(b.V, peer, !aMaster, ground); } }
        void Ok(string w, bool ok) { Console.WriteLine((ok ? "ok    " : "WRONG ") + w); if (!ok) { _bad++; Console.WriteLine($"   A {string.Join(' ', a.V.Values)}\n   B {string.Join(' ', b.V.Values)}\n   disk {b.Disk}"); log.TakeLast(8).ToList().ForEach(x => Console.WriteLine("     " + x)); } }
        string Val(Set s, string k) => s.V[k].Value; var was = new Dictionary<string, Setting>(b.V);
        a.V["weight_unit"] = new("Pounds", "UserFile"); a.V["tpis_enabled"] = new("True", "UserFile"); a.V["refuel_rate_type"] = new("Quick", "UserFile");
        Boot(a, "A", b, () => typed); Boot(b, "B", a, () => "guest-id");
        Go(30); Ok("options: the guest gets the creator's", Val(b, "weight_unit") == "Pounds" && Val(b, "tpis_enabled") == "True" && Val(b, "refuel_rate_type") == "Quick" && a.Writes == 0); Ok("options: no ID typed by the creator, both keep their own", Val(b, Options.Sb) == "bbb" && Val(a, Options.Sb) == "aaa");
        typed = "crew"; Go(30); Ok("SimBrief ID typed by the creator is on both PCs", Val(a, Options.Sb) == "crew" && Val(b, Options.Sb) == "crew"); int n = a.Writes + b.Writes; aMaster = false; Go(60); Ok("handing over the controls changes nothing", a.Writes + b.Writes == n);
        Boot(b, "B2", a, () => ""); aMaster = true; Go(40); Ok("guest's FenixSync restarted: still the creator's values", Val(b, "weight_unit") == "Pounds" && Val(b, Options.Sb) == "crew" && b.Writes + a.Writes == n);
        peer = false; Go(90); Ok("session over: the guest has every own value back", was.All(x => b.V[x.Key] == x.Value) && b.Disk is null or ""); Ok("session over: the creator's ID is back too", Val(a, Options.Sb) == "aaa" && Val(a, "weight_unit") == "Pounds");
        peer = true; Go(30); b.O = null!; Boot(b, "B3", a, () => ""); peer = false; Go(90); Ok("crash in a session: put back at the next start", was.All(x => b.V[x.Key] == x.Value));
        ground = false; peer = true; Go(30); Ok("in flight: only the SimBrief ID changes", Val(b, "weight_unit") == "Kilograms" && Val(b, Options.Sb) == "crew"); ground = true; Go(15); Ok("after landing the options follow", Val(b, "weight_unit") == "Pounds");
        b.V["refuel_rate_type"] = new("Realistic", "UserFile"); Go(15); Ok("creator's option is put on again", Val(b, "refuel_rate_type") == "Quick"); a.V["tpis_enabled"] = new("False", "UserFile"); Go(15); Ok("an option changed by the creator follows", Val(b, "tpis_enabled") == "False");
        peer = false; Go(90); Ok("again everything back", was.All(x => b.V[x.Key].Value == x.Value.Value)); Ok("nothing about the ID in the log", !log.Any(l => l.Contains("crew") || l.Contains("bbb") || l.Contains("aaa")));
        // The app says who made the session, whoever has the controls.
        int ra = 1, rb = 0; peer = false; Go(90); Boot(a, "A4", b, () => typed, () => ra); Boot(b, "B4", a, () => "guest-id", () => rb); aMaster = false; peer = true; Go(30);
        Ok("role from the app beats who has the controls", Val(a, Options.Sb) == "crew" && Val(b, Options.Sb) == "crew" && Val(b, "weight_unit") == "Pounds" && Val(a, "weight_unit") == "Pounds");
        peer = false; Go(90); Ok("and everything comes back", Val(b, Options.Sb) == "bbb" && Val(a, Options.Sb) == "aaa"); Boot(b, "B5", a, () => "");
        b.Dead = true; n = b.Writes; peer = true; Go(120); Ok("a refused option is not tried for ever", b.Writes - n <= 12);
    }
    static void PowerTest()
    {
        bool Both(bool on) => A.Ext == on && B.Ext == on; int Autos() => A.Auto + B.Auto; int n;
        Two(before: () => A.Ext = true); Check("power: opposite at the start, one press on one PC", Both(true) && Autos() == 1);
        foreach (bool aMade in new[] { true, false }) foreach (bool on in new[] { true, false })
        { Two(before: () => { A.Role = aMade ? 1 : 0; B.Role = aMade ? 0 : 1; (aMade ? A : B).Ext = on; (aMade ? B : A).Ext = !on; }); Check($"power: opposite at the start, {(aMade ? "A" : "B")} made the session with it {(on ? "on" : "off")}", Both(on) && Autos() == 1 && (aMade ? A : B).Auto == 0); }
        Two(); A.Ext_(); Run(2500); Check("power: switched on here, on there within 2.5 s", Both(true) && B.Auto == 1 && A.Auto == 0); B.Ext_(); Run(2500); Check("power: and off again by the other pilot", Both(false) && A.Auto == 1); n = Autos(); Run(60000); Check("power: then nothing more is pressed", Autos() == n);
        Two(before: () => { A.Role = 1; B.Role = 0; }); B.Ext_(); Run(20000); Check("power: the last switch beats the maker of the session", Both(true) && A.Auto == 1 && B.Auto == 0);
        Two(); A.Ext_(); Run(100); B.Ext_(); Run(15000); Check("power: both press at the same moment", A.Ext == B.Ext); Two(); A.Ext_(); Run(400); B.Ext_(); Run(20000); Check("power: both press 0.4 s apart", A.Ext == B.Ext); Two(); A.Ext_(); Run(1000); B.Ext_(); Run(20000); Check("power: the other presses while it is being switched", A.Ext == B.Ext);
        Two(); A.Ext_(); Run(300); A.Ext_(); Run(300); A.Ext_(); Run(15000); Check("power: three quick presses", Both(true));
        Two(); B.DropPwr = 1; A.Ext_(); Run(20000); Check("power: a lost press is made again", Both(true) && B.Auto == 2);
        Two(); B.DropPwr = 99; A.Ext_(); Run(120000); Check("power: a button that does not react is pressed 3 times, not for ever", B.Auto == Power.Tries && A.Ext && A.Auto == 0); B.DropPwr = 0; A.Ext_(); Run(5000); A.Ext_(); Run(15000); Check("power: the next switch works again", Both(true));
        Two(before: () => { A.Ext = true; B.Plug(false); }); Run(30000); Check("power: no ground power there, nothing is pressed", Autos() == 0 && A.Ext); B.Plug(true); Run(12000); Check("power: plugged in later, then it follows", Both(true) && B.Auto + A.Auto == 1);
        Two(); A.Ext_(); Run(6000); n = Autos(); A.Plug(false); B.Plug(false); Run(9000); A.Plug(true); B.Plug(true); Run(30000); Check("power: unplugged and plugged in on both, nobody presses", Both(false) && Autos() == n);
        Two(); A.Ext_(); Run(6000); n = Autos(); A.Lamp = true; Run(20000); A.Lamp = false; Run(20000); Check("power: a lamp test is not a switch", Both(true) && Autos() == n); B.Lamp = true; Run(9000); A.Ext_(); Run(9000); B.Lamp = false; Run(15000); Check("power: switched during a lamp test of the other, corrected after it", Both(false));
        Two(); A.Ext_(); Run(6000); A.Cut = true; Run(40000); A.Ext_(); Run(5000); B.Ext_(); Run(3000); B.Ext_(); Run(20000); A.Cut = false; Run(25000); Check("power: switched on both while disconnected, the later one wins", Both(true));
        Two(.3); A.Ext_(); Run(25000); Check("power: 30% of messages lost", Both(true) && A.Auto == 0);
        Two(); A.Ext_(); Run(6000); B.Boot(); Run(25000); Check("power: the other helper restarted, nothing changes", Both(true) && A.Auto == 0 && B.Auto == 1);
        for (int k = 0, bad = 0; k < 40; k++) { Two(k % 4 * .1, () => { A.Ext = R.Next(2) == 0; B.Ext = R.Next(2) == 0; A.Role = R.Next(2); B.Role = 1 - A.Role; }); for (int i = R.Next(6); i > 0; i--) { (R.Next(2) == 0 ? A : B).Ext_(); Run(R.Next(4000)); } Run(40000); if (A.Ext != B.Ext) bad++; if (k == 39) Check($"power: 40 random sessions end the same ({bad} did not)", bad == 0); }
    }
    static void FmsTest()
    {
        const string V1 = "perf.takeOff.v1", Flex = "perf.takeOff.flexTemp", Ldg = "perf.landing.flaps"; int n; bool Eq() => A.Fms_ == B.Fms_; string W() => Eq() ? "" : $" [{A.Fms_} / {B.Fms_}]";
        void Both(Action<Pc> f) { f(A); f(B); } void Route(Pc p) { p.Put("origin", "LFBO"); p.Put("destination", "LFPG"); p.Put("alternate", "LFPO"); p.Put("cruiseAlt", "33000"); }
        void Start(double loss = 0, Action? more = null) => Two(loss, () => { A.Role = 1; B.Role = 0; Both(Route); more?.Invoke(); });
        Start(); A.Key("PERF 1 3 5 LSK1L 1 3 8 LSK2L 1 4 2 LSK3L 5 5 LSK4R INIT 3 5 0 LSK6L"); Run(30000); Check("MCDU data: everything typed arrives, nothing is corrected" + W(), Eq() && A.D(V1) == "135" && A.D("cruiseAlt") == "35000" && A.FmsWrites + B.FmsWrites + A.Pressed == 0 && Same);
        Start(); A.Key("INIT"); Run(9000); B.DropKeys = 99; A.Key("PERF 1 3 5 LSK1L 5 5 LSK4R INIT"); B.DropKeys = 0; n = B.Pressed; Run(12000); Check("MCDU data: lost speeds are put right without a key or a page change" + W(), Eq() && B.D(V1) == "135" && B.FmsWrites == 2 && B.Pressed == n && A.FmsWrites == 0); n = B.FmsWrites; Run(60000); Check("MCDU data: then nothing more is written", B.FmsWrites == n && A.FmsWrites == 0);
        Start(); A.Key("PERF 1 3 5 LSK1L INIT"); Run(9000); A.DropKeys = 99; B.Key("PERF 1 3 3 LSK1L INIT"); A.DropKeys = 0; Run(12000); Check("MCDU data: the other pilot's later speed wins, also over the session's maker" + W(), Eq() && A.D(V1) == "133");
        Start(more: () => { A.Put(V1, "130"); B.Put(V1, "140"); B.Put("perf.takeOff.vr", "141"); }); Check("MCDU data: different at the start: the maker's, and what only the guest has" + W(), Eq() && A.D(V1) == "130" && A.D("perf.takeOff.vr") == "141");
        Start(more: () => Both(p => p.Put(Flex, "55"))); A.Key("INIT"); Run(9000); B.DropKeys = 99; A.Key("PERF CLEAR LSK4R INIT"); B.DropKeys = 0; Run(12000); Check("MCDU data: a cleared flex is cleared there too" + W(), Eq() && B.D(Flex) == "0");
        Start(more: () => Both(p => p.Put(V1, "135"))); A.Put(V1, "0"); Run(15000); Check("MCDU data: a speed that vanished by itself comes back, never a 0" + W(), Eq() && A.D(V1) == "135" && B.FmsWrites == 0);
        Start(); A.Key("INIT"); Run(9000); B.DropKeys = 99; A.Key("3 7 0 LSK6L FPLN"); B.DropKeys = 0; Run(9000); Check("MCDU data: here the pages are the same again before anything is typed", A.Page == B.Page); Run(20000); Check("MCDU data: a lost cruise level is typed on INIT, then the old page is back" + W(), Eq() && B.D("cruiseAlt") == "37000" && B.Page == "FPLN" && A.Page == "FPLN" && A.Pressed == 0);
        Start(); A.Key("FPLN"); Run(9000); A.Put(Ldg, "3"); A.E.Data!.Used("DEST     APPR", "LSK4R", new(T, A.E.Id)); A.E.Data!.Read(A.F); Run(25000); Check("MCDU data: landing flaps are set on the approach page, then the old page is back" + W(), Eq() && B.D(Ldg) == "3" && B.Page == "FPLN" && A.Pressed == 0);
        Two(0, () => { A.Role = 1; B.Role = 0; Route(A); }); A.Key("PERF"); Run(60000); Check("MCDU data: an empty flight plan is filled in: FROM/TO, alternate, cruise level" + W(), Eq() && B.D("alternate") == "LFPO" && B.D("cruiseAlt") == "33000" && B.Page == "PERF" && A.Pressed == 0);
        Start(more: () => B.Put("destination", "EGLL")); A.Key("PERF"); B.Put("cruiseAlt", "20000"); n = B.Pressed; Run(40000); Check("MCDU data: another destination is left alone, and nothing is typed into that plan", B.D("destination") == "EGLL" && B.Pressed == n && B.D("cruiseAlt") == "20000");
        Start(); Both(p => p.F["aircraft.fms.flightPhase"] = "Climb"); A.Put(V1, "0"); B.Put(V1, "135"); B.Put("cruiseAlt", "20000"); Run(40000); Check("MCDU data: in flight the takeoff data and cruise level are left alone", A.D(V1) == "0" && B.D("cruiseAlt") == "20000" && A.FmsWrites + B.FmsWrites + A.Pressed + B.Pressed == 0);
        Start(); A.Key("PERF"); Both(p => p.Note = "INITIALIZE WEIGHTS"); B.Put("cruiseAlt", "0"); Run(20000); Check("MCDU data: a message of the aircraft is no typed text: no waiting, and it stays" + W(), Eq() && B.Page == "PERF" && B.Pad == "" && B.Note != "");
        Start(); A.Key("PERF"); B.RefuseFms = true; B.Put("cruiseAlt", "0"); Run(120000); Check("MCDU data: refused by Fenix: 3 tries, and the scratchpad is clean", B.D("cruiseAlt") == "0" && B.Pad == "" && B.Page == "PERF" && B.Log.Count(l => l.Contains("cruise level") && l.Contains("->")) == 3);
        int early = 0; for (int w = 0; w < 24; w++) { Start(); A.Key("PERF"); B.Put("cruiseAlt", "0"); Run(8000 + w * 250); (w % 2 == 0 ? A : B).Key("1 4 0 LSK1L"); Run(20000); foreach (var p in new[] { A, B }) for (int c = 0; c < 12 && p.Pad != ""; c++) p.Key("CLEAR"); Run(40000); if (!Eq() || A.D(V1) != "140" || A.Page != B.Page || A.Pad != "" || B.Pad is not ("" or "NOT ALLOWED")) { early++; Tell($"typing at {w}{W()}"); } } Check($"MCDU data: a pilot who types while a page is visited keeps the page and the entry ({early} of 24 went wrong)", early == 0);
        for (int k = 0, bad = 0; k < 40; k++)
        {
            string[] keys = ["PERF 1 3 0 LSK1L", "PERF 1 4 1 LSK1L", "PERF 5 0 LSK4R", "PERF CLEAR LSK4R", "INIT 3 1 0 LSK6L", "INIT L F B D LSK2L", "PERF 1 4 5 LSK3L", "FPLN", "INIT"];
            Start(k % 4 * .1); for (int i = 1 + R.Next(5); i > 0; i--) { var p = R.Next(2) == 0 ? A : B; if (R.Next(2) == 0) p.Other.DropKeys = R.Next(8); p.Key(keys[R.Next(keys.Length)]); p.Other.DropKeys = 0; Run(R.Next(9000)); }
            Run(6000); foreach (var p in new[] { A, B, A, B }) { for (int c = 0; c < 12 && p.Pad != ""; c++) p.Key("CLEAR"); Run(3000); if (p.Tmpy) { p.Tmpy = false; p.Fpl = ["LFPG", "=DISC", "EGLL"]; } }   // half typed text and an open TMPY are the pilot's own
            Run(70000); if (!Eq()) { bad++; Tell($"session {k}{W()}"); } if (k == 39) Check($"MCDU data: 40 random sessions end the same ({bad} did not)", bad == 0);
        }
    }
    static void BrakeTest()
    {
        bool Both(int sel) => A.Ab == sel && B.Ab == sel; int Autos() => A.AbAuto + B.AbAuto; int n; void Start(double loss = 0, Action? more = null) => Two(loss, () => { A.Role = 1; B.Role = 0; A.Hands = true; more?.Invoke(); });
        Start(); A.AbHand(1); Run(2500); Check("autobrake: LO here, LO there within 2.5 s", Both(1) && Autos() == 1); B.AbHand(2); Run(2500); Check("autobrake: the other pilot changes to MED", Both(2) && A.AbAuto == 1); A.AbHand(2); Run(2500); Check("autobrake: and off again", Both(0)); n = Autos(); Run(60000); Check("autobrake: then nothing more is pressed", Autos() == n);
        Start(more: () => A.Ab = 2); Run(1000); Check("autobrake: different at the start, as in the aircraft of the session's maker", Both(2) && A.AbAuto == 0 && B.AbAuto == 1); Start(more: () => B.Ab = 1); Check("autobrake: on only at the guest's at the start: switched off there", Both(0) && A.AbAuto == 0);
        Start(more: () => { A.Ab = 1; B.Ab = 3; }); B.AbHand(3); Run(200); B.AbHand(2); Run(4000); Check("autobrake: the same button does not make them opposite", Both(2));
        Start(); B.AbDrop = 1; A.AbHand(2); Run(12000); Check("autobrake: a lost press is made again", Both(2) && B.AbAuto == 2); Start(); B.AbDrop = 99; A.AbHand(2); Run(90000); Check("autobrake: a button that does not react is pressed 3 times", B.AbAuto == Autobrake.Tries && A.Ab == 2);
        Start(); A.AbHand(2); Run(6000); n = Autos(); A.Ab = 0; Run(4000); Check("autobrake: disarmed by the pedals in the aircraft that flies: off there too", Both(0) && Autos() == n + 1);
        Start(); A.AbHand(2); Run(6000); A.Fast = B.Fast = true; n = Autos(); B.Ab = 0; Run(20000); Check("autobrake: off by itself at the pilot who is not in control: the flying one keeps it, nothing pressed at speed", A.Ab == 2 && Autos() == n); A.Fast = B.Fast = false; Run(8000); Check("autobrake: put on again there once slow", Both(2) && A.AbAuto == 0);
        Start(); A.AbHand(2); Run(6000); A.Fast = B.Fast = true; n = Autos(); A.Ab = 0; Run(4000); Check("autobrake: at speed it is still switched off", Both(0) && Autos() == n + 1); B.AbHand(1); Run(8000); Check("autobrake: at speed it is never switched on for the other", A.Ab == 0);
        foreach (bool slip in new[] { false, true }) { Start(); A.AbHand(2); Run(6000); n = Autos(); A.Slip = B.Slip = slip; A.Lamp = B.Lamp = true; Run(6000); A.Lamp = B.Lamp = false; Run(20000); Check($"autobrake: a light test changes nothing{(slip ? ", also when the lights come before the switch" : "")}", Both(2) && Autos() == n); }
        Start(); A.AbHand(1); Run(6000); n = Autos(); B.AbPower = false; B.Ab = 0; Run(20000); Check("autobrake: no power there, nothing is pressed", Autos() == n && A.Ab == 1); B.AbPower = true; Run(8000); Check("autobrake: power back, then it follows", Both(1));
        Start(more: () => { A.Ab = 3; B.Air = true; }); Run(60000); Check("autobrake: MAX is refused in the air: 3 tries, then left", B.AbAuto == Autobrake.Tries && B.Ab == 0 && A.Ab == 3); B.Air = false; Run(8000); Check("autobrake: and tried again on the ground", Both(3));
        Start(more: () => { A.Ab = 1; B.Slow = true; }); Run(60000); Check("autobrake: LO is refused when stopped: 3 tries, then left", B.AbAuto == Autobrake.Tries && B.Ab == 0 && A.Ab == 1); B.Slow = false; Run(8000); Check("autobrake: and tried again when it moves", Both(1) && B.AbAuto == Autobrake.Tries + 1);
        Start(); A.AbHand(1); Run(300); B.AbHand(2); Run(15000); Check("autobrake: both press 0.3 s apart", A.Ab == B.Ab); Start(.3); A.AbHand(2); Run(25000); Check("autobrake: 30% of messages lost", Both(2) && A.AbAuto == 0); B.Boot(); Run(25000); Check("autobrake: the other helper restarted", Both(2) && A.AbAuto == 0);
        for (int k = 0, bad = 0; k < 40; k++) { Start(k % 4 * .1, () => { A.Ab = R.Next(4); B.Ab = R.Next(4); }); for (int i = R.Next(6); i > 0; i--) { (R.Next(2) == 0 ? A : B).AbHand(1 + R.Next(3)); Run(R.Next(4000)); } Run(40000); if (A.Ab != B.Ab) bad++; if (k == 39) Check($"autobrake: 40 random sessions end the same ({bad} did not)", bad == 0); }
    }
    static void Tell(string what) { Console.WriteLine("  * " + what); foreach (var p in new[] { A, B }) Console.WriteLine($"    {p.Name} {p.Page} pad '{p.Pad}': " + string.Join(" # ", p.Log.TakeLast(9))); }
    static int _bad;
    static void Check(string what, bool ok) { Console.WriteLine((ok ? "ok    " : "WRONG ") + what); if (!ok) { _bad++; foreach (var p in new[] { A, B }) { Console.WriteLine($"   {p.Name}: page {p.Page} pad '{p.Pad}' route {p.Rt} {string.Join(' ', p.Val)}"); foreach (var l in p.Log.TakeLast(8)) Console.WriteLine("     " + l); } } }
    static bool Same => A.Page == B.Page && A.Pad == B.Pad && A.Val.All(v => B.Val[v.Key] == v.Value) && Engine.Fields.All(f => A.F[f.Name] == B.F[f.Name]);
    const string Cargo = "fenix.efb.ui.plannedCargo", Plan = "fenix.efb.simbriefPlanJson", Pax = "fenix.efb.ui.plannedPassengerCount";
    public static int All(int seed, string only)
    {
        R = new(seed);         if (only == "arrival") ArrivalTest(); else if (only == "departure") DepartureTest(); else if (only == "data") FmsTest(); else { if (only != "rest") Mcdu(); if (only != "mcdu") { PowerTest(); BrakeTest(); if (only == "") { FmsTest(); ArrivalTest(); } FcuTest(); OptionsTest(); } }
        Console.WriteLine(_bad == 0 ? "ALL OK" : $"{_bad} WRONG"); return _bad;
    }
    static void ArrivalTest()
    {
        foreach (var (route, want) in new[] { ("LFBO AFRI8S LFBO/I14LY", "AFRI8S I14LY"), ("LFBO AFRI8S LFBO/R14R.ADIMO", "AFRI8S R14R.ADIMO"), ("LFBO LFBO/D32L", "- D32L"), ("LFBO LMB8S LFBO/14L", "LMB8S 14L"), ("LFPG DCT DVR EGLL", ""), ("LFBO", ""), ("", ""), ("LFPG DCT CF14L EGLL/I27L", "- I27L"), ("LIMC LAGEN2E LIMC", "LAGEN2E -") }) Check($"arrival: {route} is {want}", Arrival.Of(route) == want);
        void St(double loss = 0) => Two(loss, () => { A.Role = 1; B.Role = 0; foreach (var p in new[] { A, B }) { p.Put("origin", "LFBO"); p.Put("destination", "EGLL"); } }); void Slow(Pc p, string keys) { foreach (var k in keys.Split(' ')) { p.Key(k); Run(1000); } } bool Ok(string v) => A.Real == B.Real && Arrival.Of(A.Real) == v && !A.Tmpy && !B.Tmpy && A.Page == B.Page; string W() => $" [{A.Real} {A.Page} / {B.Real} {B.Page}]"; int n; const string Open = "FPLN LSK6L LSK1R ", All = Open + "LSK3L LSK4L LSK6R";
        St(); A.Air = B.Air = true; B.DropKeys = 99; Slow(A, All); B.DropKeys = 0; Run(60000); Check("arrival: in flight, where the page says UTC" + W(), Ok("AFRI8S I14LY") && A.Pressed == 0);
        St(); Slow(A, All); Run(40000); Check("arrival: chosen on both, nothing pressed again" + W(), Ok("AFRI8S I14LY") && B.Pressed == 6 && A.Pressed == 0);
        St(); Slow(A, Open + "LSK3L"); B.DropKeys = 1; Slow(A, "LSK4L LSK6R"); Run(60000); Check("arrival: a lost STAR is chosen by name" + W(), Ok("AFRI8S I14LY") && A.Pressed == 0);
        St(); Slow(A, Open); B.DropKeys = 1; Slow(A, "LSK5L LSK4L LSK6R"); Run(60000); Check("arrival: a lost runway" + W(), Ok("AFRI8S I14RY") && A.Pressed == 0);
        St(); B.DropKeys = 99; Slow(A, All); B.DropKeys = 0; Run(60000); Check("arrival: all keys lost" + W(), Ok("AFRI8S I14LY") && A.Pressed == 0); n = B.Pressed; Run(60000); Check("arrival: then nothing more", n == B.Pressed && B.Erased == 0);
        St(); Slow(A, Open + "LSK3L"); B.Page = "PERF"; Run(6000); Check("arrival: going back to the page erases nothing" + W(), B.Erased == 0 && B.Tmpy); Slow(A, "LSK4L LSK6R"); Run(80000); Check("arrival: half chosen, then another page here" + W(), Ok("AFRI8S I14LY") && A.Pressed == 0);
        St(); Slow(A, Open + "ARROW_UP ARROW_UP ARROW_UP LSK3L LSK4L"); B.DropKeys = 1; Slow(A, "LSK6R"); Run(60000); Check("arrival: a lost INSERT, with a VIA the Fenix chose" + W(), Ok("AFRI8S R14R.ADIMO") && A.Pressed == 0);
        St(); B.DropKeys = 99; Slow(A, Open + "ARROW_UP ARROW_UP ARROW_UP ARROW_UP LSK3L LSK3L LSK6L LSK6R"); B.DropKeys = 0; Run(60000); Check("arrival: VOR without a STAR, over the VIA page" + W(), Ok("- D32L") && A.Pressed == 0);
        St(); Slow(A, All); Run(5000); A.DropKeys = 99; Slow(B, Open + "LSK5L LSK5L LSK6R"); A.DropKeys = 0; Run(60000); Check("arrival: the later choice of the other pilot wins" + W(), Ok("ASPE8S I14RY") && B.Pressed == 6);
        St(); Slow(A, All); Run(20000); n = B.Pressed + A.Pressed; B.Act = B.Act with { Star = "NONE" }; Run(60000); Check("arrival: a STAR flown past on one PC is not chosen again" + W(), n == A.Pressed + B.Pressed && B.Act.Star == "NONE");
        St(); B.NoList = true; B.DropKeys = 99; Slow(A, All); B.DropKeys = 0; Run(200000); Check("arrival: not in the lists here: given up, no temporary plan left" + W(), !B.Tmpy && B.Act.Appr[0] == '-' && A.Act.Star == "AFRI8S" && A.Page == B.Page && B.Log.Count(l => l.Contains("not in the lists")) == 3);
        St(); Slow(A, All); Run(12000); B.Act = new("ILS14R-Y", "NONE", "LMB8S"); B.Page = "ARR"; Run(300); n = B.Erased; A.Cut = true; Slow(B, "LSK3L"); A.Cut = false; Run(20000); Check("arrival: a pilot who is still choosing is left alone", B.Erased == n);
        for (int k = 0, bad = 0; k < 30; k++) { St(k % 3 * .1); for (int i = 1 + R.Next(3); i > 0; i--) { var p = R.Next(3) == 0 ? B : A; Slow(p, "FPLN LSK6L LSK1R"); foreach (var x in new[] { $"LSK{R.Next(3, 6)}L", $"LSK{R.Next(3, 6)}L", "FPLN", "LSK6R" }) { if (R.Next(3) == 0) p.Other.DropKeys = 1; Slow(p, x); p.Other.DropKeys = 0; } Run(R.Next(15000)); } Run(150000); if (A.Real != B.Real || A.Tmpy != B.Tmpy) { bad++; Console.WriteLine($"  * session {k}{W()} {A.Tmpy} {B.Tmpy}"); foreach (var p in new[] { A, B }) Console.WriteLine($"    {p.Name}: {string.Join(" # ", p.Log)}"); } if (k == 29) Check($"arrival: 30 random sessions end the same ({bad} did not)", bad == 0); }
    }
    static void DepartureTest()
    {
        foreach (var (route, dep, arr) in new[] { ("LFBO/32R RIBO7B RIBOU LFBO", "32R RIBO7B", ""), ("KSFO/28L KSFO KLAX", "28L -", ""), ("KSFO/28L TRUKN2.ORRCA ORRCA KLAX", "28L TRUKN2.ORRCA", ""), ("KSFO/28L TRUKN2.ORRCA ORRCA DCT BURGL IRNMN2 KLAX/I25L", "28L TRUKN2.ORRCA", "BURGL.IRNMN2 I25L"),
            ("KSFO/28L KSFO DCT BURGL IRNMN2 KLAX/I25L", "28L -", "BURGL.IRNMN2 I25L"), ("LFBO LFBO", "", ""), ("", "", ""), ("LFBO/32R RIBO7B LFBO/I14LY", "32R RIBO7B", "- I14LY"), ("LFBO/32R LFBO AFRI8S LFBO/I14LY", "32R -", "AFRI8S I14LY") })
            Check($"departure: {route} is '{dep}' and '{arr}'", Departure.Of(route) == dep && Arrival.Of(route) == arr);
        void St(double loss = 0) => Two(loss, () => { A.Role = 1; B.Role = 0; foreach (var p in new[] { A, B }) { p.Put("origin", "LFBO"); p.Put("destination", "EGLL"); } }); void Slow(Pc p, string keys) { foreach (var k in keys.Split(' ')) { p.Key(k); Run(1000); } }
        bool Ok(string v) => A.Real == B.Real && Departure.Of(A.Real) == v && !A.Tmpy && !B.Tmpy && A.Page == B.Page; string W() => $" [{A.Real} {A.Page} / {B.Real} {B.Page}]"; int n; const string Open = "FPLN LSK1L LSK1L ", All = Open + "LSK3L LSK3L LSK6R";
        St(); Slow(A, All); Run(40000); Check("departure: chosen on both, nothing pressed again" + W(), Ok("14R FINO7A") && B.Pressed == 6 && A.Pressed == 0);
        St(); B.DropKeys = 99; Slow(A, All); B.DropKeys = 0; Run(60000); Check("departure: all keys lost" + W(), Ok("14R FINO7A") && A.Pressed == 0); n = B.Pressed; Run(60000); Check("departure: then nothing more", n == B.Pressed && B.Erased == 0);
        St(); Slow(A, Open + "LSK5L"); B.DropKeys = 1; Slow(A, "LSK2L LSK6R"); Run(60000); Check("departure: a lost SID" + W(), Ok("32R AMOL7B") && A.Pressed == 0);
        St(); Slow(A, Open); B.DropKeys = 1; Slow(A, "LSK5L LSK2L LSK6R"); Run(60000); Check("departure: a lost runway" + W(), Ok("32R AMOL7B") && A.Pressed == 0);
        St(); Slow(A, Open + "LSK4L"); B.DropKeys = 2; Slow(A, "ARROW_UP ARROW_UP ARROW_UP LSK2L LSK6R"); Run(60000); Check("departure: a list that is scrolled elsewhere here" + W(), Ok("32L SFO5") && A.Pressed == 0);
        St(); B.DropKeys = 99; Slow(A, Open + "LSK2L ARROW_UP ARROW_UP ARROW_UP ARROW_UP ARROW_UP LSK3L ARROW_DOWN ARROW_DOWN ARROW_DOWN LSK2R"); Slow(A, "ARROW_DOWN LSK2R LSK6R"); B.DropKeys = 0; Run(90000); Check("departure: a transition above the SID in the list" + W(), Ok("14L TRUKN2.DEDHD") && A.Pressed == 0);
        St(); Slow(A, Open + "LSK2L ARROW_UP ARROW_UP ARROW_UP ARROW_UP ARROW_UP LSK3L LSK6R"); Run(5000); B.DropKeys = 99; Slow(A, Open + "ARROW_RIGHT ARROW_UP LSK2R LSK6R"); B.DropKeys = 0; Run(90000); Check("departure: only the transition is different" + W(), Ok("14L TRUKN2.DEDHD") && A.Pressed == 0);
        B.DropKeys = 99; Slow(A, Open + "ARROW_RIGHT LSK2R LSK6R"); B.DropKeys = 0; Run(90000); Check("departure: back to no transition" + W(), Ok("14L TRUKN2") && A.Pressed == 0);
        St(); B.DropKeys = 99; Slow(A, Open + "LSK2L ARROW_UP ARROW_UP ARROW_UP ARROW_UP ARROW_UP ARROW_UP LSK3L LSK6R"); B.DropKeys = 0; Run(90000); Check("departure: a runway without a SID" + W(), Ok("14L -") && A.Pressed == 0);
        St(); Slow(A, All); Run(5000); A.DropKeys = 99; Slow(B, Open + "LSK5L LSK2L LSK6R"); A.DropKeys = 0; Run(60000); Check("departure: the later choice of the other pilot wins" + W(), Ok("32R AMOL7B") && B.Pressed == 6);
        St(); Slow(A, Open + "LSK3L"); B.Page = "PERF"; Run(6000); Check("departure: going back to the page erases nothing" + W(), B.Erased == 0 && B.Tmpy); Slow(A, "LSK3L LSK6R"); Run(80000); Check("departure: half chosen, then another page here" + W(), Ok("14R FINO7A") && A.Pressed == 0);
        St(); Slow(A, All); Run(20000); foreach (var p in new[] { A, B }) p.F[Pc.Fm + "flightPhase"] = "Climb"; Run(3000); n = A.Pressed + B.Pressed; B.Dep = new("---", "------", "------"); Run(60000); Check("departure: flown past on one PC, nothing is chosen again", n == A.Pressed + B.Pressed);
        St(); Slow(A, All); Slow(A, "PERF 1 3 5 LSK1L"); Run(20000); bool typed = A.F[Pc.Fm + "perf.takeOff.v1"] == "135" && B.F[Pc.Fm + "perf.takeOff.v1"] == "135"; B.DropKeys = 99; Slow(A, Open + "LSK5L LSK2L LSK6R"); B.DropKeys = 0; Run(90000); Check("departure: the speeds of the old runway do not come back" + W(), typed && Ok("32R AMOL7B") && A.F[Pc.Fm + "perf.takeOff.v1"] == "0" && B.F[Pc.Fm + "perf.takeOff.v1"] == "0");
        const string Star = "FPLN LSK6L LSK1R LSK3L LSK4L "; bool Eq(string v) => A.Real == B.Real && Arrival.Of(A.Real) == v && !A.Tmpy && !B.Tmpy;
        St(); B.DropKeys = 99; Slow(A, Star + "LSK4R LSK6R"); B.DropKeys = 0; Run(90000); Check("arrival: a STAR with its transition" + W(), Eq("BURGL.AFRI8S I14LY") && A.Pressed == 0);
        St(); B.Entries = ["NO TRANS", "FRASR"]; B.DropKeys = 99; Slow(A, Star + "LSK4R LSK6R"); B.DropKeys = 0; Run(120000); Check("arrival: a waypoint before the STAR that is no transition here" + W(), Arrival.Of(B.Real) == "AFRI8S I14LY" && !B.Tmpy && A.Pressed == 0); n = B.Pressed; Run(90000); Check("arrival: then it is left like that", n == B.Pressed);
        for (int k = 0, bad = 0; k < 30; k++) { St(k % 3 * .1); for (int i = 1 + R.Next(3); i > 0; i--) { var p = R.Next(3) == 0 ? B : A; bool d = R.Next(3) > 0; Slow(p, d ? "FPLN LSK1L LSK1L" : "FPLN LSK6L LSK1R"); foreach (var x in new[] { $"LSK{R.Next(d ? 2 : 3, 6)}L", R.Next(2) == 0 ? "ARROW_UP" : "LSK3L", $"LSK{R.Next(3, 6)}{(R.Next(3) == 0 ? "R" : "L")}", "FPLN", "LSK6R" }) { if (R.Next(3) == 0) p.Other.DropKeys = 1; Slow(p, x); p.Other.DropKeys = 0; } Run(R.Next(15000)); } Run(200000); if (A.Real != B.Real || A.Tmpy != B.Tmpy) { bad++; Console.WriteLine($"  * session {k}{W()} {A.Tmpy} {B.Tmpy}"); foreach (var p in new[] { A, B }) Console.WriteLine($"    {p.Name}: {string.Join(" # ", p.Log)}"); } if (k == 29) Check($"departure: 30 random sessions end the same ({bad} did not)", bad == 0); }
    }
    static void Waits()
    {
        var w = new PageWait(); w.Shown(0, "INIT"); Check("page wait: nothing pressed, no wait", w.Ready(0, 0));
        w.Pressing(0); w.Released(0, 1000); Check("page wait: not before the page is there", !w.Ready(0, 1100) && !w.Ready(0, 1700)); w.Shown(0, "INIT"); Check("page wait: the same picture is no new page", !w.Ready(0, 1700));
        w.Shown(0, "FUEL PRED"); Check("page wait: the page is there", !w.Ready(0, 1200) && w.Ready(0, 1250)); Check("page wait: the other MCDU does not wait", w.Ready(1, 1000));
        w.Pressing(0); w.Released(0, 5000); Check("page wait: a key that opens nothing holds up for 1.2 s", !w.Ready(0, 6199) && w.Ready(0, 6200)); w.Pressing(0); Check("page wait: typing does not wait", w.Ready(0, 6200));
    }
    static void Mcdu()
    {
        Waits();
        Two(); A.Key("INIT 3 5 LSK5L"); Run(1500); Check("typing appears on the other PC", Same && B.Val["INIT5L"] == "35"); int n = B.Pressed; Run(20000); Check("nothing pressed again afterwards", B.Pressed == n && A.Pressed == 0);
        Two(.3, () => { foreach (var p in new[] { A, B }) { p.Put("origin", "LFBO"); p.Put("destination", "LFPG"); } }); A.Key("INIT 3 5 LSK5L 3 6 0 LSK6L"); Run(15000); Check("30% of messages lost", Same && B.Val["INIT6L"] == "FL360");
        Two(); A.Key("PERF"); Run(3000); B.DropKeys = 1; A.Key("1 4 0 LSK1L"); Run(15000); Check("a lost digit: entry typed again on the wrong PC", Same && B.Val["PERF1L"] == "140" && A.Pressed == 0);
        Two(); A.Key("PERF 1 4 0"); Run(400); B.DropKeys = 1; A.Key("LSK1L"); Run(15000); Check("a lost line key", Same && A.Val["PERF1L"] == "140");
        Two(); B.DropKeys = 1; A.Key("PERF"); Run(8000); Check("a lost page key", Same && B.Page == "PERF");
        // A real MCDU can be quicker than the pilot's own Fenix opens its pages.
        Two(); A.Key("INIT"); B.DropKeys = 1; A.Key("ARROW_RIGHT"); Run(9000); Check("quick keys: the other PC dropped the arrow", Same && B.Page == "FUEL PRED" && A.Pressed == 0);
        Two(); A.Key("INIT"); A.DropKeys = 1; A.Key("ARROW_RIGHT"); Run(12000); Check("quick keys: his own Fenix dropped the arrow, both on his page", Same && A.Page == "INIT" && B.Page == "INIT" && A.Pressed == 0);
        A.Key("3 5 LSK5L"); Run(6000); Check("quick keys: then an entry goes to the same page", Same && B.Val["INIT5L"] == "35");
        Two(); A.Key("INIT"); A.DropKeys = 1; A.Key("ARROW_RIGHT"); Run(1000); A.Key("LSK5L"); Run(12000); Check("quick keys: a line key right after that ends on his page", Same && B.Page == A.Page);
        Two(); A.Key("PERF"); B.DropKeys = 0; A.DropKeys = 1; A.Key("LSK6R"); Run(15000); Check("quick keys: a line key his own Fenix dropped", Same && A.Page == "PERF" && A.Pressed == 0);
        Two(); A.Key("FPLN"); Run(3000); B.DropKeys = 1; A.Key("LSK6L"); A.Key("LSK1R"); Run(20000); Check("arrival page: the key that opens LAT REV was lost", Same && B.Page == "ARR" && A.Pressed == 0);
        Two(); A.Key("FPLN"); Run(3000); B.Page = "PERF"; Run(250); A.Key("LSK6L"); Run(1500); Check("a line key on another page opens the right page first", B.Page == "LREV EGLL"); A.Key("LSK1R"); Run(3000); B.Page = "INIT"; Run(250); A.Key("LSK3L"); Run(3000); Check("arrival: the same runway from another page", B.Page == "ARR" && B.Picks == 1 && A.Picks == 1);
        A.Key("LSK6R"); Run(4000); int picks = B.Picks; B.Page = "INIT"; Run(12000); Check("after INSERT the arrival is not chosen again", Same && B.Page == "FPLN" && B.Picks == picks && A.Pressed == 0);
        Two(); A.Key("FPLN"); Run(3000); A.Key("ARROW_UP ARROW_UP"); Run(1500); B.Top = 0; Run(250); A.Key("LSK1L"); Run(3000); Check("the flight plan scrolled elsewhere here: the same waypoint opens", B.Page == A.Page && B.Page == "LREV EGLL");
        Two(); A.Key("FPLN"); Run(3000); A.Key("LSK6L"); Run(1000); A.Key("LSK1R"); Run(1000); A.Key("LSK4L"); Run(1000); A.Key("LSK6R"); Run(9000); Check("after INSERT nobody goes back to the arrival page", Same && B.Page == "FPLN" && B.Picks == 1 && B.Pressed == 5 && A.Pressed == 0);
        Two(); A.Key("FPLN"); Run(3000); B.Pad = "32000"; Run(1200); A.Key("LSK6L"); Run(3000); Check("text left here does not go into the flight plan", B.Page == "LREV EGLL" && B.Rt == A.Rt && B.Pad == "");
        Two(); B.DropKeys = 1; A.Key("4 5"); Run(8000); Check("a lost scratchpad letter", Same && B.Pad == "45");
        Two(); A.Key("INIT 3 5 LSK5L"); Run(6000); B.Key("5 0 LSK5L"); Run(10000); Check("the later entry of the other pilot wins", Same && A.Val["INIT5L"] == "50");
        Two(); A.Key("1 2 LSK5L"); Run(5000); A.DropKeys = 1; B.Key("4 7 LSK5L"); Run(15000); Check("PC that lost a key is corrected, not the last editor", Same && A.Val["INIT5L"] == "47" && B.Pressed == 3);
        Two(); A.F[Cargo] = "2500"; Run(5000); Check("EFB value copied", Same && B.F[Cargo] == "2500"); B.F[Cargo] = "3100"; Run(5000); Check("EFB newest wins the other way", Same && A.F[Cargo] == "3100"); n = A.Writes + B.Writes; Run(30000); Check("EFB quiet afterwards", A.Writes + B.Writes == n);
        Two(); var big = new StringBuilder(); for (int i = 0; i < 14000; i++) big.Append(R.Next().ToString("x")); A.F[Plan] = big.ToString(); Run(3000); A.Key("4"); Run(900); Check("keys pass while a long flight plan travels", B.Pad == "4"); Run(60000); Check($"flight plan of {big.Length / 1000} KB arrived", Same);
        Two(.1); A.F[Plan] = big.ToString(0, 20000); A.F[Cargo] = "900"; Run(200000); Check("20 KB plan with 10% loss", Same);
        Two(); A.Cut = true; Run(3000); A.F[Cargo] = "1000"; Run(5000); B.F[Cargo] = "2000"; A.F[Pax] = "150"; Run(30000); A.Cut = false; Run(20000); Check("both changed while disconnected: later one wins, per field", Same && A.F[Cargo] == "2000" && B.F[Pax] == "150");
        Two(); A.F[Cargo] = "1000"; A.F[Pax] = "150"; A.F[Plan] = "{x}"; Run(6000); foreach (var f in Engine.Fields) B.F[f.Name] = f.Type == "String" ? "" : "0"; Run(12000); Check("Fenix restarted on one PC: values come back", B.F[Plan] == "{x}" && A.F[Plan] == "{x}" && B.F[Pax] == "150");
        Two(); B.Refuse = Cargo; A.F[Cargo] = "1000"; Run(60000); Check("a refused value is not pushed back or retried for ever", A.F[Cargo] == "1000" && B.Writes == 3);
        Two(); A.Key("INIT"); Run(3000); A.Key("3"); B.Key("4"); A.Key("5"); Run(15000); Check("both type at once: same in the end", Same);
        bool R2(string rt) => Same && A.Rt == rt && B.Rt == rt;
        Two(); A.Key("FPLN C L N LSK3L"); Run(3000); A.Key("LSK6R"); Run(20000); Check("F-PLN: a waypoint arrives, nothing repeated", R2("LFPG =DISC CLN =DISC EGLL") && A.Pressed == 0 && B.Pressed == 6);
        Two(); A.Key("FPLN C L N"); Run(600); B.DropKeys = 1; A.Key("LSK3L"); Run(15000); Check("F-PLN: a lost line key", R2("LFPG =DISC CLN =DISC EGLL TMPY") && A.Pressed == 0);
        Two(); A.Key("FPLN"); Run(3000); B.DropKeys = 4; A.Key("C L N LSK3L"); Run(1500); A.Key("LSK6R"); Run(40000); Check("F-PLN: waypoint lost, but not the INSERT after it", R2("LFPG =DISC CLN =DISC EGLL") && A.Pressed == 0);
        Two(); A.Key("FPLN C L N LSK3L"); Run(5000); B.DropKeys = 1; A.Key("LSK6R"); Run(15000); Check("F-PLN: a lost INSERT", R2("LFPG =DISC CLN =DISC EGLL") && A.Pressed == 0);
        Two(); A.Key("FPLN C L N LSK3L"); Run(5000); A.Key("CLEAR"); Run(600); B.DropKeys = 1; A.Key("LSK3L"); Run(20000); Check("F-PLN: a lost discontinuity CLR", Same && A.Rt == B.Rt && A.Pressed == 0 && A.Rt != "LFPG =DISC CLN =DISC EGLL TMPY");
        Two(); A.Key("FPLN C L N LSK3L"); Run(5000); A.Key("LSK6R"); Run(5000); B.Key("CLEAR"); Run(600); A.DropKeys = 1; B.Key("LSK2L"); Run(20000); Check("F-PLN: the other pilot's CLR of a waypoint, lost here", Same && A.Rt == B.Rt && !A.Fpl.Contains("CLN") && B.Pressed == 6);
        Two(); A.Key("FPLN C L N LSK3L"); Run(1300); B.Key("CLEAR LSK2L"); Run(30000); Check("F-PLN: a deleted waypoint does not come back", Same && A.Rt == B.Rt && !A.Fpl.Contains("CLN"));
        Two(); A.Key("FPLN"); Run(4000); B.Fpl.Insert(2, "DVR"); n = B.Pressed; Run(60000); Check("F-PLN: an unexplained difference is only logged, once", n == B.Pressed && A.Pressed == 0 && B.Fpl.Contains("DVR") && B.Log.Count(l => l.Contains("F-PLN differs")) == 1);
        Two(); A.Key("FPLN"); Run(4000); B.Fpl.Insert(2, "DVR"); n = B.Pressed; B.DropKeys = 4; A.Key("C L N LSK3L"); Run(60000); Check("F-PLN: no repeat when it would not make both the same", B.Pressed == n + 4 && !B.Fpl.Contains("CLN") && A.Pressed == 0);
        Two(); A.Key("FPLN"); Run(4000); n = B.Pressed; B.Top = 1; Run(12000); Check("F-PLN: scrolled further is not a different route", !B.Log.Concat(A.Log).Any(l => l.Contains("differs")) && A.Rt == B.Rt);
        foreach (var wait in new[] { 0, 5000 })
        { Two(); A.Key("FPLN"); Run(3000); B.DropKeys = 5; A.Key("B I G LSK3L"); Run(wait); A.Key("LSK2L"); Run(25000); Check($"F-PLN: several with this name, the same one is chosen ({wait / 1000} s to choose)", R2("LFPG =DISC BIG =DISC EGLL TMPY") && A.Chosen.Contains("51N") && B.Chosen == A.Chosen && A.Pressed == 0); }
        Two(.3); A.Key("FPLN C L N LSK3L"); Run(6000); A.Key("LSK6R"); Run(40000); Check("F-PLN: 30% of messages lost", R2("LFPG =DISC CLN =DISC EGLL"));
    }
}

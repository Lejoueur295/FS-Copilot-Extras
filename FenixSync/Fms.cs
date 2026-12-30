using System.Globalization;
using FsCopilot.Simulation;

namespace FenixSync;

/// <summary>
/// Compares what the flight computers hold, whatever page the MCDUs show: takeoff speeds, flex, flaps, trim and shift,
/// departure and destination, alternate, cruise level and landing flaps.
///  * The last pilot who changed a value decides. Before anybody did: a filled value goes before an empty one, then the pilot who made the session.
///  * Fenix takes the takeoff values straight away. The others are typed on the MCDU that wasn't used for the longest time (Engine).
///  * An empty value is only copied where a pilot emptied it (flex, shift), never a speed: written as 0 the MCDU shows it as a real 0.
///  * Takeoff values, alternate and cruise level: only before the flight. Later each Fenix changes and clears them by itself.
///  * Departure and destination are only filled in where they are missing: typing them again would throw the route away.
/// </summary>
/// <param name="write">Writes a value straight into Fenix.</param>
/// <param name="type">Types a value on an MCDU. False: not possible right now.</param>
/// <param name="role">Told by the FS Copilot app: 1 made the session, 0 joined it, -1 not known.</param>
public sealed class Fms(string id, Action<string, string, string> write, Func<int, string, bool> type, Action<Fms.State> send, Action<string> log, Func<long> now, Func<int> role)
{
    public sealed record Item(string Name, string Say, string Kind, bool Clears = false);
    static ProgramEntry E(string what) => FenixSync.Names.All.FlightData.GetValueOrDefault(what) ?? new(ExtraProgram.None + "." + what, "", []);
    static Item I(string what, string say, bool clears = false) => new(E(what).Name, say, E(what).Type, clears);
    static readonly string[] Order = ["v1", "vr", "v2", "flex", "flaps", "trim", "shift", "from", "alternate", "cruise", "landing_flaps", "route", "departure"];
    public static readonly Item[] Items =
    [
        I("v1", "V1"), I("vr", "VR"), I("v2", "V2"), I("flex", "flex temperature", true), I("flaps", "takeoff flaps"),
        I("trim", "takeoff trim"), I("shift", "takeoff shift", true),
        I("from", "FROM/TO"), I("alternate", "alternate"), I("cruise", "cruise level"), I("landing_flaps", "landing flaps"), I("route", "arrival"), I("departure", "departure"),
    ];
    public const int Flaps = 4, Ths = 5, FromTo = 7, Alternate = 8, Cruise = 9, Landing = 10, Arr = 11, Dep = 12; /// <summary>Chosen from the lists of the MCDU, not typed.</summary>
    public static bool Listed(int i) => i is Arr or Dep; static readonly string Dest = E("to").Name, Phase = E("phase").Name;
    public static readonly string[] Names = [.. Items.Select(i => i.Name).Append(Dest).Append(Phase).Distinct()];   // arrival and departure are read from one value
    public static string? Writable(string name) => Items.FirstOrDefault(i => i.Name == name) is { Kind: not "" } i ? i.Kind : null;
    // What one PC tells the other. Who: 1 this PC decided it, 2 the other one, 0 nobody yet.
    public sealed record State(string Phase, string[] Values, long[] When, int[] Who, int Role);

    const int Tries = 3, Steady = 4000, Again = 6000, Every = 5000, Old = 15000; static int N => Items.Length;
    string[]? _me; string _phase = "", _peerId = ""; State? _peer; bool _met; long _sentAt = -99999, _peerAt = -99999; string _sent = "";
    readonly long[] _since = new long[N], _peerSince = new long[N], _wroteAt = new long[N], _triedAt = new long[N]; readonly Stamp[] _s = new Stamp[N]; readonly string[] _wrote = new string[N]; readonly int[] _tried = new int[N]; readonly bool[] _gone = new bool[N]; bool _alike;

    static string Number(string? v) => double.TryParse(v, CultureInfo.InvariantCulture, out var x) && Math.Abs(x) > 0.04 ? Math.Round(x, 1).ToString(CultureInfo.InvariantCulture) : "";
    // The values as they are compared, "" is an empty field. Null when Fenix didn't tell them all.
    static string[]? From(IReadOnlyDictionary<string, string?> r)
    {
        if (Names.Any(n => n != Items[Arr].Name && n != Items[Dep].Name && (!r.TryGetValue(n, out var x) || x == null))) return null;
        var v = Items.Select(i => i.Name).Select((n, i) => i == Arr ? Arrival.Of(r.GetValueOrDefault(n)) : i == Dep ? Departure.Of(r.GetValueOrDefault(n)) : i is FromTo or Alternate ? r[n]!.Trim() : Number(r[n])).ToArray();
        if (v[FromTo] != "" || r[Dest]!.Trim() != "") v[FromTo] += "/" + r[Dest]!.Trim();
        if (v[Ths] == "" && v[Flaps] != "") v[Ths] = "0";   // with flaps entered, a trim of 0 is an entry
        return v;
    }

    // The line keys of each value, by MCDU page. A change belongs to the pilot whose key made it, with the stamp
    // of that key: both PCs know it.
    static readonly (string Page, string Key, int[] Items)[] Lines =
        [.. Order.SelectMany((what, i) => E(what).Keys.Select(k => (Page: k[..^6], Key: k[^5..], Item: i))).GroupBy(x => (x.Page, x.Key)).Select(g => (g.Key.Page, g.Key.Key, g.Select(x => x.Item).ToArray()))];
    public static IReadOnlyList<(string Page, string Key, int[] Items)> LineKeys => Lines;
    readonly (Stamp S, long At)[] _key = new (Stamp, long)[Items.Length]; (Stamp S, long At) _any = (default, -99999);
    // Either pilot pressed a line key on this page, or clicked on the tablet (page "").
    public void Used(string page, string key, Stamp s)
    {
        _any = (s, now()); foreach (var l in Lines) if (l.Key == key && page.Contains(l.Page)) foreach (int i in l.Items) _key[i] = _any;
    }
    Stamp Maker(int i) => now() is var t && _key[i].S.T > 0 && t - _key[i].At < 6000 ? _key[i].S : _any.S.T > 0 && t - _any.At < 5000 ? _any.S : default;

    // A reading of Fenix.
    public void Read(IReadOnlyDictionary<string, string?> r)
    {
        if (From(r) is not { } v) return; long t = now(); _phase = r[Phase]!;
        for (int i = 0; i < N; i++)
        {
            if (_me == null) { _since[i] = t; continue; }
            if (_me[i] == v[i]) continue;
            _since[i] = t; bool ours = _wrote[i] == v[i] && t - _wroteAt[i] < 20000; var by = Maker(i); _gone[i] = v[i] == "" && by.T == 0 && !ours;
            if (by.T > 0 && !ours && _met && by.Newer(_s[i])) { _s[i] = by; _tried[i] = 0; if (i == Arr) _alike = false; }
        }
        _me = v;
    }
    public void OnPeer(string peer, State p)
    {
        if (p.Values.Length != N || p.When.Length != N || p.Who.Length != N) return;
        if (peer != _peerId) { _peerId = peer; _peer = null; Array.Clear(_tried); }
        _met = true; long t = _peerAt = now();
        for (int i = 0; i < N; i++)
        {
            if (_peer == null || _peer.Values[i] != p.Values[i]) { _peerSince[i] = t; _tried[i] = 0; }
            var s = new Stamp(p.When[i], p.Who[i] == 1 ? peer : id); if (p.Who[i] != 0 && s.Newer(_s[i])) { _s[i] = s; _tried[i] = 0; if (i == Arr) _alike = false; }
        }
        _peer = p;
    }
    // When a pilot decided this value, and the page wasn't free: not counted as a try.
    public Stamp Decided(int i) => _s[i];
    // As near to the other pilot's as the lists here allow: left until one of them changes.
    public void Enough(int i) => _tried[i] = Tries + 1;
    public void Later(int i) { if (_tried[i] > 0) _tried[i]--; _triedAt[i] = now() + 30000; }
    bool PeerLeads(State p) => p.Role != role() && (p.Role == 1 || role() == 1) ? p.Role == 1 : string.CompareOrdinal(_peerId, id) < 0;
    bool TheirsWins(int i, string mine, string theirs, State p)
    {
        if (theirs == "") return Items[i].Clears && _s[i].T > 0 && _s[i].By == _peerId;
        // Empty here: filled in, unless this pilot emptied it on purpose.
        if (mine == "") return _gone[i] || !Items[i].Clears || _s[i].T == 0 || _s[i].By != id;
        return _s[i].T > 0 && (_s[i].By == id || _s[i].By == _peerId) ? _s[i].By == _peerId : PeerLeads(p);
    }
    // quiet: nobody has touched an MCDU for some seconds, and every key has arrived.
    public void Tick(bool connected, bool quiet)
    {
        if (_me is not { } me) return; if (!connected) { _peer = null; return; }
        long t = now(); var say = _phase + string.Join('|', me) + string.Join('|', _s.Select(s => s.T));
        if (t - _sentAt > Every || say != _sent && t - _sentAt > 500)
        { _sent = say; _sentAt = t; send(new(_phase, me, [.. _s.Select(s => s.T)], [.. _s.Select(s => s.T == 0 ? 0 : s.By == id ? 1 : 2)], role())); }
        if (_peer is not { } p || t - _peerAt > Old || !quiet) return;
        bool before = _phase == "PreFlight" && p.Phase == "PreFlight";
        for (int i = 0; i < N; i++)
        {
            string mine = me[i], theirs = p.Values[i];
            if (mine == theirs || i == Arr && !before && Arrival.NoEntry(mine) == Arrival.NoEntry(theirs)) { _tried[i] = 0; if (i == Arr && mine != "") _alike = true; continue; }
            // Once both had the arrival that was chosen last, a difference comes from flying along it: each Fenix
            // drops the part behind it.
            if (i == Arr && _alike || Listed(i) && (me[FromTo] == "" || me[FromTo] != p.Values[FromTo])) continue;
            if (i is Landing or Arr ? _phase == "Done" || p.Phase == "Done" : !before) continue;
            if (t - _since[i] < Steady || t - _peerSince[i] < Steady || t - _triedAt[i] < Again || !TheirsWins(i, mine, theirs, p)) continue;
            // Another runway takes the speeds off until a pilot confirms them. Those of the old runway don't come
            // back from the other PC.
            if (i < 3 && mine == "" && me[Dep] != p.Values[Dep]) continue;
            if (i == FromTo && (mine != "" || theirs.Length != 9) || i is Alternate or Cruise && (me[FromTo] == "" || me[FromTo] != p.Values[FromTo])) continue;
            if (_tried[i] >= Tries) { if (_tried[i]++ == Tries) log($"MCDU: {Items[i].Say} stays {Show(mine)} here, {Show(theirs)} there: Fenix does not take it"); continue; }
            _wrote[i] = theirs; _wroteAt[i] = t;
            if (Items[i].Kind != "") write(Items[i].Name, Items[i].Kind, theirs == "" ? "0" : theirs); else if (!type(i, theirs)) continue;
            _tried[i]++; _triedAt[i] = t; log($"MCDU: {Items[i].Say} {Show(mine)} -> {Show(theirs)}, as on the other PC");
            if (Items[i].Kind == "") return;   // one at a time on the MCDU
        }
    }
    static string Show(string v) => v == "" ? "(empty)" : v;
}

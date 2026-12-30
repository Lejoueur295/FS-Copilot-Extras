// Aircraft options and the SimBrief ID: the pilot who made the session decides, for that session only.
//  * Fenix always saves a changed setting for good. So this PC's own value is written to a file first, and put back when
//    the session ends, when FenixSync closes, or at the next start if something crashed. With Fenix closed: OwnFile.cs.
//  * Options change only on the ground, the SimBrief ID can change at any time.
//  * Never shared, never read: Navigraph sign-in, Hoppie code, Pushover keys, printer, screens, volumes, GSX choices.
using System.Text.Json;

namespace FenixSync;

public interface ISettings { void Set(string key, string value); void Default(string key); }
public sealed record Setting(string Value, string Source);

/// <param name="role">Told by the FS Copilot app: 1 made the session, 0 joined it, -1 not known.</param>
public sealed class Options(ISettings fenix, Func<string?> load, Action<string> save, Func<string> simbriefId, Action<int, string> send, Action<string> log, Func<long> now, string id, Func<int>? role = null)
{
    // The setting that holds the SimBrief ID, and the settings shared for the session: "simbrief:" and "options:"
    // in the Fenix's Extras file.
    public static readonly string Sb = Names.All.SimbriefOption;
    public static readonly string[] Shared = [.. Names.All.Options];
    public static readonly string[] Keys = Sb == "" ? Shared : [.. Shared, Sb];
    const int Settle = 5000, Gone = 60000, Every = 20000;

    Dictionary<string, Mine> _mine = Read(load()); Dictionary<string, Setting> _now = []; Dictionary<string, string> _theirs = []; int _theirRank = -1; string _theirId = "";
    readonly Dictionary<string, (string Value, int Times, long At)> _tried = []; long _peerAt = -1, _seenAt = now(), _sentAt = -99999; int _rank = -1; string _sent = ""; bool _saidAir;
    static Dictionary<string, Mine> Read(string? s) { try { return s is null or "" ? [] : JsonSerializer.Deserialize<Dictionary<string, Mine>>(s) ?? []; } catch (JsonException) { return []; } }
    static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    static string Name(string k) => k == Sb ? "SimBrief ID" : k;
    public bool Host => _rank >= 0 && _theirRank >= 0 && (_rank != _theirRank ? _rank > _theirRank : string.CompareOrdinal(id, _theirId) < 0);
    public bool Borrowed => _mine.Count > 0;

    public void OnMessage(string from, int rank, string json)
    {
        try { _theirs = (JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? []).Where(x => Keys.Contains(x.Key)).ToDictionary(x => x.Key, x => x.Value); } catch (JsonException) { return; }
        if (from != _theirId || rank != _theirRank) _tried.Clear();
        _theirId = from; _theirRank = rank;
    }

    // Call after each reading of Fenix's settings.
    public void Step(IReadOnlyDictionary<string, Setting> read, bool peer, bool master, bool ground)
    {
        long t = now(); if (read.Count == 0) return; if (_over) peer = false;
        _now = read.Where(x => Keys.Contains(x.Key)).ToDictionary(x => x.Key, x => x.Value);
        if (peer) { _seenAt = t; if (_peerAt < 0) _peerAt = t; }
        else if (t - _seenAt > Gone) { _peerAt = -1; _rank = _theirRank = -1; _theirs = []; _tried.Clear(); _sent = ""; Restore(ground, []); return; }
        if (_peerAt < 0 || t - _peerAt < Settle) return;
        // Who made the session is decided once: handing over the controls later must not change it.
        int told = role?.Invoke() ?? -1; if (told >= 0) _rank = told; else if (_rank < 0) _rank = master ? 1 : 0;
        var typed = simbriefId().Trim();
        var mine = Shared.Where(_now.ContainsKey).ToDictionary(k => k, k => _mine.TryGetValue(k, out var m) && Same(m.Applied, _now[k].Value) ? m.Value : _now[k].Value); if (typed != "") mine[Sb] = typed;
        var json = JsonSerializer.Serialize(mine);
        if (json != _sent && t - _sentAt > 2000 || t - _sentAt > Every) { _sent = json; _sentAt = t; send(_rank, json); }
        if (_theirRank < 0) return;
        var want = !Host ? _theirs : typed != "" ? new Dictionary<string, string> { [Sb] = typed } : [];
        Restore(ground, want.Keys);
        bool held = false;
        foreach (var (k, v) in want)
        {
            if (!_now.TryGetValue(k, out var have) || Same(have.Value, v) || v == "" && k == Sb) continue;
            if (k != Sb && !ground) { held = true; continue; }
            var n = _tried.GetValueOrDefault(k); if (n.Value != v) n = (v, 0, -99999);
            if (n.Times >= 3 || t - n.At < 5000) continue;
            if (!_mine.TryGetValue(k, out var m)) _mine[k] = new(have.Value, have.Source, v); else _mine[k] = m with { Applied = v };
            save(JsonSerializer.Serialize(_mine));   // first the copy, then the change
            _tried[k] = (v, n.Times + 1, t); fenix.Set(k, v); log($"options: {Name(k)} {(k == Sb ? "filled in" : $"{have.Value} -> {v}")} for this session");
        }
        if (held && !_saidAir) log("options: some differ from the other pilot's; they are matched on the ground"); _saidAir = held;
    }

    // The session is over now: the next reading puts everything back, without waiting for the other pilot to
    // return.
    public void End() { _over = true; _seenAt = now() - Gone * 10L; }
    bool _over;
    // Fenix is closed: the own values go straight into its settings file.
    public void EndInFile(string path) { if (_mine.Count > 0 && OwnFile.PutBack(path, _mine, log)) { _mine.Clear(); _tried.Clear(); save(""); } }

    // Puts back this PC's own values, except those the session still uses.
    public void Restore(bool ground, IEnumerable<string> keep)
    {
        var k0 = keep.ToHashSet(); bool any = false;
        foreach (var (k, m) in _mine.ToList())
        {
            if (k0.Contains(k) || k != Sb && !ground || !_now.TryGetValue(k, out var have)) continue;
            // Something else than what this program wrote: the pilot changed it, and keeps it.
            bool back = Same(have.Value, m.Value);
            if (!back && Same(have.Value, m.Applied))
            {
                var n = _tried.GetValueOrDefault("<" + k); if (now() - n.At < 5000) continue; if (n.Times >= 5) continue;
                _tried["<" + k] = ("", n.Times + 1, now());
                if (m.Source == "UserFile") fenix.Set(k, m.Value); else fenix.Default(k);
                log($"options: {Name(k)} put back to your own"); continue;   // the copy is dropped once Fenix shows the old value
            }
            _mine.Remove(k); _tried.Remove("<" + k); any = true;
        }
        if (any) save(_mine.Count == 0 ? "" : JsonSerializer.Serialize(_mine));
    }
}

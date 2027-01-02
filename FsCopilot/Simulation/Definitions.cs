using Avalonia.Platform;

namespace FsCopilot.Simulation;

using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.RegularExpressions;
using Connection;
using Jint;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

public partial class Definitions : IReadOnlyCollection<Definition>
{
    private static readonly IDeserializer Deserializer = new DeserializerBuilder()
        .WithObjectFactory(type =>
        {
            if (type == typeof(Config)) return new Config();
            if (type == typeof(Config.Link)) return new Config.Link();
            return Activator.CreateInstance(type)!;
        })
        .WithNamingConvention(UnderscoredNamingConvention.Instance)
        // .IgnoreUnmatchedProperties()
        .Build();

    private static readonly Regex UpdatedRx =
        new(@"^\s*#\s*Updated:\s*(?<date>.+?)\s*$",
            RegexOptions.Compiled | RegexOptions.Multiline | RegexOptions.CultureInvariant);

    private readonly Definition[] _links;


    public string Name { get; }
    public DateTime UpdatedAt { get; }
    public string[] Ignore { get; }
    public string[] Pointer { get; }
    public string[] Notes { get; }

    private Definitions(string name, DateTime updatedAt, Definition[] links, string[] ignore, string[] pointer, string[] notes)
    {
        Name = name;
        UpdatedAt = updatedAt;
        _links = links;
        Ignore = ignore;
        Pointer = pointer;
        Notes = notes;
    }

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.NonPublicConstructors, typeof(Config))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.NonPublicConstructors, typeof(Config.Link))]
    private static Config? ParseConfig(string yaml) => Deserializer.Deserialize<Config?>(yaml);

    public static bool TryLoadTree(string path, out DefinitionNode node) => TryLoadTree(path, [], out node);

    // above: the profiles that led to this one. One that includes itself would never end.
    private static bool TryLoadTree(string path, string[] above, out DefinitionNode node)
    {
        if (above.Contains(path, StringComparer.OrdinalIgnoreCase))
        {
            Log.Warning("[Definitions] {Module} includes itself, left out: {Way}", path, above);
            node = DefinitionNode.Empty;
            return false;
        }
        Config? cfg;
        string text;
        try
        {
            var cfgFile = File.ReadAllText(Path.Combine([AppContext.BaseDirectory, "Definitions", ..path.Split('/')])).Trim();
            if (string.IsNullOrWhiteSpace(cfgFile))
            {
                node = DefinitionNode.Empty;
                return true;
            }
            text = cfgFile;
            cfg = ParseConfig(cfgFile);
            if (cfg == null)
            {
                node = DefinitionNode.Empty;
                return false;
            }
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            Log.Warning("[Definitions] {Module} doesn't exist, its controls are not shared", path);
            node = DefinitionNode.Empty;
            return false;
        }
        catch (Exception e)
        {
            Log.Error(e, "[Definitions] Failed to load {Module} configuration", path);
            node = DefinitionNode.Empty;
            return false;
        }

        var master = (cfg.Master ?? [])
            .Where(m => !string.IsNullOrWhiteSpace(m.Get))
            .Select(m => new Definition(false, m.Get, m.Local ?? m.Set, m.Skp, m.Repair) { Local = !string.IsNullOrWhiteSpace(m.Local), Only = m.Only?.Trim().ToLowerInvariant(), Session = m.Session, Fix = Inputs(m.Fix), Pic = m.Pic, Watch = m.Watch }).ToArray();
        var shared = (cfg.Shared ?? [])
            .Where(m => !string.IsNullOrWhiteSpace(m.Get))
            .Select(m => new Definition(true, m.Get, m.Local ?? m.Set, m.Skp, m.Repair) { Local = !string.IsNullOrWhiteSpace(m.Local), Only = m.Only?.Trim().ToLowerInvariant(), Follow = m.Follow, Keys = m.Follow && !string.IsNullOrWhiteSpace(m.Keys) ? m.Keys.Trim() : null, Steps = m.Steps, Wait = m.Wait, Then = m.Then, Guard = m.Guard, When = m.When, Session = m.Session, Fix = Inputs(m.Fix), Pic = m.Pic, FlyingPic = m.Flying?.Trim().Equals("pic", StringComparison.OrdinalIgnoreCase) == true, Watch = m.Watch || m.Entry, Entry = m.Entry, Exact = m.Exact, Retype = m.Retype }).ToArray();
        var passenger = (cfg.Passenger ?? [])
            .Where(m => !string.IsNullOrWhiteSpace(m.Get))
            .Select(m => new Definition(true, m.Get, m.Set, m.Skp) { Passenger = true }).ToArray();
        // From the pilot in control too, unless somebody has taken the engines.
        var engine = (cfg.Engine ?? [])
            .Where(m => !string.IsNullOrWhiteSpace(m.Get))
            .Select(m => new Definition(false, m.Get, m.Set, m.Skp) { Engine = true }).ToArray();
        var areas = Areas(text, (cfg.Master ?? []).Concat(cfg.Shared ?? []).Concat(cfg.Engine ?? []).Concat(cfg.Passenger ?? []));
        foreach (var def in master.Concat(shared).Concat(passenger)) def.Area = areas.GetValueOrDefault(def.Get, CrewArea.Other);
        foreach (var def in engine) def.Area = CrewArea.Engines;
        master = [..master, ..engine];
        var ignore = (cfg.Ignore ?? []).Where(i => !string.IsNullOrWhiteSpace(i)).Select(i => i.Trim()).ToArray();
        var pointer = (cfg.Pointer ?? []).Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim()).ToArray();
        var notes = (cfg.Notes ?? []).Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim()).ToArray();
        node = new(path, (cfg.Include ?? [])
            .Select(i =>
            {
                var loaded = TryLoadTree(i, [..above, path], out var child);
                return (loaded, child);
            })
            .Where(def => def.loaded)
            .Select(def => def.child)
            .ToArray(), master, shared, ignore, pointer, notes)
        {
            Match = (cfg.Match ?? []).Where(m => !string.IsNullOrWhiteSpace(m)).Select(m => m.Trim()).ToArray(),
            Passenger = passenger
        };
        return true;
    }

    [GeneratedRegex(@"^\s*-\s*get:\s*[""']?(?<name>[^,""'#]+)[^#]*(?:#(?<said>.*))?$")]
    private static partial Regex GetLine();

    // Which area each line belongs to: what it says itself, its name, the comment behind it, the heading above it.
    private static Dictionary<string, CrewArea> Areas(string text, IEnumerable<Config.Link> links)
    {
        var areas = new Dictionary<string, CrewArea>();
        string? heading = null;
        foreach (var line in text.Split('\n').Select(l => l.Trim()))
        {
            if (line.StartsWith('#')) { if (!line.Contains("get:") && !line.Contains("set:")) heading = line; continue; }
            if (line.EndsWith(':')) heading = null;      // master:, shared:
            if (GetLine().Match(line) is not { Success: true } m) continue;
            var name = m.Groups["name"].Value.Trim();
            areas.TryAdd(name, CrewAreas.Of(name, m.Groups["said"].Value, heading));
        }
        foreach (var link in links)
            if (!string.IsNullOrWhiteSpace(link.Area) && !string.IsNullOrWhiteSpace(link.Get))
                if (CrewAreas.Parse(link.Area) is { } area) areas[link.Get.Split(',')[0].Trim()] = area;
                else Log.Warning("[Definitions] {Name}: there is no area {Area}", link.Get, link.Area);
        return areas;
    }

    public static IEnumerable<string> Report() => Directory
        .EnumerateFiles(Path.Combine(AppContext.BaseDirectory, "Definitions"), "*.yaml").Order(StringComparer.Ordinal)
        .Select(file => Load(Path.GetFileNameWithoutExtension(file)))
        .Select(d => $"{d.Name}: {d.Count(x => !x.Shared)} from the pilot in control, {d.Count(x => x.Shared)} shared");

    public static Definitions Load(string name)
    {
        var cfgFile = LoadModule($"{name}.yaml") ?? string.Empty;
        if (!TryLoadTree($"{name}.yaml", out var node)) return new(name, DateTime.MinValue, [], [], [], []);
        var master = new List<Definition>();
        var shared = new List<Definition>();
        var ignore = new List<string>();
        var pointer = new List<string>();
        var notes = new List<string>();
        Collect(node, master, shared, ignore, pointer, notes);
        // Already shared: the same line, now open to passengers too. Two lines would write it twice.
        foreach (var p in Passengers(node))
            if (shared.Find(s => !s.Local && s.Get.Equals(p.Get, StringComparison.OrdinalIgnoreCase)) is { } line) line.Passenger = true;
            else shared.Add(p);
        var simVars = master.Concat(shared).ToArray();
        if (node.Match.Length > 0)
            foreach (var def in simVars) def.LiveOnly = !Listed(node.Match, def.Get);
        return new(name, TryReadUpdatedUtc(cfgFile) ?? DateTime.MinValue, simVars, ignore.ToArray(), pointer.ToArray(), notes.ToArray());
    }

    // In a match: list, by name or by a start ending in *.
    internal static bool Listed(IEnumerable<string> list, string name) => list.Any(m =>
        m.EndsWith('*') ? name.StartsWith(m[..^1], StringComparison.OrdinalIgnoreCase) : name.Equals(m, StringComparison.OrdinalIgnoreCase));

    // The same profile without some entries.
    public Definitions Without(Func<Definition, bool> dropped) =>
        new(Name, UpdatedAt, _links.Where(l => !dropped(l)).ToArray(), Ignore, Pointer, Notes);

    private static string? LoadModule(string path)
    {
        try
        {
            return File.ReadAllText(Path.Combine([AppContext.BaseDirectory, "Definitions", ..path.Split('/')])).Trim();
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            Log.Information("[Definitions] Failed to load {Module} configuration", path);
            return null;
        }
        catch (Exception e)
        {
            Log.Error(e, "[Definitions] Failed to load {Module} configuration", path);
            return null;
        }
    }

    private static void Collect(DefinitionNode node, List<Definition> master, List<Definition> shared, List<string> ignore,
        List<string> pointer, List<string> notes)
    {
        notes.AddRange(node.Notes);
        foreach (var child in node.Include) Collect(child, master, shared, ignore, pointer, notes);
        master.AddRange(node.Master);
        shared.AddRange(node.Shared);
        ignore.AddRange(node.Ignore);
        pointer.AddRange(node.Pointer);
    }

    private static IEnumerable<Definition> Passengers(DefinitionNode node) => node.Include.SelectMany(Passengers).Concat(node.Passenger);

    private static DateTime? TryReadUpdatedUtc(string cfgFile)
    {
        var m = UpdatedRx.Match(cfgFile);
        if (!m.Success) return null;

        var raw = m.Groups["date"].Value.Trim();

        // ISO format
        if (DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dt))
            return dt;

        // yyyy-MM-dd HH:mm:ss format
        if (DateTime.TryParseExact(raw, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out dt))
            return dt;

        return null;
    }

    /// <returns>Null when it can't be read or written: the profile that was there stays.</returns>
    public static Definitions? Save(string name, byte[] file)
    {
        try
        {
            if (ParseConfig(new StreamReader(new MemoryStream(file)).ReadToEnd()) == null) throw new InvalidDataException("The profile is empty");
            var definitionsPath = Path.Combine([AppContext.BaseDirectory, "Definitions"]);
            if (!Directory.Exists(definitionsPath))
                Directory.CreateDirectory(definitionsPath);
            var path = Path.Combine([definitionsPath, $"{name}.yaml"]);
            File.WriteAllBytes(path + ".new", file);
            File.Move(path + ".new", path, overwrite: true);
        }
        catch (Exception e)
        {
            Log.Error(e, "[Definitions] Failed to save {Module} configuration", name);
            return null;
        }
        return Load(name);
    }

    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties
                                | DynamicallyAccessedMemberTypes.NonPublicConstructors)]
    private class Config
    {
        [YamlMember(Alias = "include")]
        public string[]? Include { get; set; } = [];
        [YamlMember(Alias = "shared")]
        public Link[]? Shared { get; set; } = [];
        [YamlMember(Alias = "master")]
        public Link[]? Master { get; set; } = [];
        // Throttles and the like, for an aircraft where somebody else than the pilot flying works them. They come from
        // the pilot in control like master:, until another crew member takes the engines.
        [YamlMember(Alias = "engine")]
        public Link[]? Engine { get; set; } = [];
        // Like shared:, and passengers may work these too (window blinds, cabin lights). Nothing else of theirs is sent.
        [YamlMember(Alias = "passenger")]
        public Link[]? Passenger { get; set; } = [];
        [YamlMember(Alias = "ignore")]
        public string[]? Ignore { get; set; } = [];
        // An instrument identifier takes every panel carrying it; add the url query
        // (e.g. 'DisplayUnits|config=Default') to name one panel of several.
        [YamlMember(Alias = "pointer")]
        public string[]? Pointer { get; set; } = [];
        // When given: only these are matched as a pilot joins and by the 30-second check, everything else is only
        // sent when it changes (Fenix buttons count their clicks: writing the count presses them).
        [YamlMember(Alias = "match")]
        public string[]? Match { get; set; } = [];
        [YamlMember(Alias = "notes")]
        public string[]? Notes { get; set; } = [];

        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)]
        public class Link
        {
            [YamlMember(Alias = "get")]
            public string Get { get; set; } = string.Empty;
            [YamlMember(Alias = "set")]
            public string? Set { get; set; }
            [YamlMember(Alias = "skp")]
            public string? Skp { get; set; }
            // Instead of set: the line isn't shared. Each PC runs this with its own value, when that changes.
            [YamlMember(Alias = "local")]
            public string? Local { get; set; }
            // With local: which PC runs it. pic (in control), other, host (made the session) or guest. Both without it.
            [YamlMember(Alias = "only")]
            public string? Only { get; set; }
            // Not synced live: only compared when a pilot joins and at the 30-second check, where a difference
            // runs set: once (an engaged autopilot, read from its light, pressed on the other PC).
            [YamlMember(Alias = "repair")]
            public bool Repair { get; set; }
            // Synced, but the other pilot's value is applied only once clicks have settled and this pilot hasn't
            // just changed it (a screen page: a click still on its way must not land on a page it wasn't meant
            // for).
            [YamlMember(Alias = "follow")]
            public bool Follow { get; set; }
            // With follow: the cockpit keys that lead to this value, by how their names start (L:INI_MCDU1_). A
            // value that changes after the other pilot's key is theirs, and is only compared once the keys are
            // quiet.
            [YamlMember(Alias = "keys")]
            public string? Keys { get; set; }
            // Repair of a knob moved by presses: how much one press moves it. The repair presses (one a second)
            // until the value matches, instead of once.
            [YamlMember(Alias = "steps")]
            public double Steps { get; set; }
            // Repair only while the pilot in control has this other value, as "NAME = VALUE" (a page picked by
            // hand: its light is on).
            [YamlMember(Alias = "when")]
            public string? When { get; set; }
            // With steps: on a shared line: seconds to let this aircraft get there by itself before the first
            // click (an autopilot mode it changes on its own a moment later than the other one). Without it: 0.15.
            [YamlMember(Alias = "wait")]
            public double Wait { get; set; }
            // With repair and steps: a knob that only prepares a value, and a push that makes it the real one (an
            // altimeter with a preselected pressure). A difference is turned in one go, then this is run.
            [YamlMember(Alias = "then")]
            public string? Then { get; set; }
            // The guard over this button (1 open, 0 closed), in an aircraft that takes nothing from a button under
            // a closed guard. When the other pilot's value finds it closed here, it's opened for a moment.
            [YamlMember(Alias = "guard")]
            public string? Guard { get; set; }
            // Synced for the session only: this PC's value is kept before the other pilot's is applied and put
            // back when the session ends (an aircraft option from the host's EFB).
            [YamlMember(Alias = "session")]
            public bool Session { get; set; }
            // With repair: a result the aircraft computes (an engine running, the APU, a pack). It's never
            // written: when it stays different from the pilot in control's, these inputs are applied again with
            // the pilot in control's values.
            [YamlMember(Alias = "fix")]
            public string[]? Fix { get; set; }
            // At the 30-second check the pilot in control's value wins, not whoever changed it last: the aircraft
            // changes it by itself too (an autopilot that disconnects).
            [YamlMember(Alias = "pic")]
            public bool Pic { get; set; }
            // For a shared: line. "pic": both pilots change it on the ground, in the air only the pilot in
            // control's counts (a trim the aircraft also moves by itself in flight).
            [YamlMember(Alias = "flying")]
            public string? Flying { get; set; }
            // Only compared, never written: a value the aircraft works out from what was typed (an FMS entry).
            // Both logs say when it differs between the two PCs.
            [YamlMember(Alias = "watch")]
            public bool Watch { get; set; }
            // Like watch, and when it still differs the entry a pilot typed last is written on the other PC (a
            // value typed into the FMS that the aircraft accepts when written).
            [YamlMember(Alias = "entry")]
            public bool Entry { get; set; }
            // With watch: any difference counts. For letters kept as numbers (7670 = LF), where the usual small
            // margin would hide another airport.
            [YamlMember(Alias = "exact")]
            public bool Exact { get; set; }
            // With watch, a typed FMS field the aircraft doesn't let others write: when it still differs, the
            // entry a pilot typed last is typed again on the other PC. The name is the field's, values with the
            // same name are one field (the two halves of an airport code).
            [YamlMember(Alias = "retype")]
            public string? Retype { get; set; }
            // Which part of the cockpit this is, when its name and comment say nothing or the wrong thing: engines,
            // fuel, electrics, systems, navigation, radios, autopilot, flight, lights, doors or other.
            [YamlMember(Alias = "area")]
            public string? Area { get; set; }
        }
    }

    // "L:NAME, Units" -> "L:NAME", the key the links are kept under.
    private static string[] Inputs(string[]? fix) =>
        fix?.Select(f => f.Split(',')[0].Trim()).Where(f => f.Length > 0).ToArray() ?? [];

    public IEnumerator<Definition> GetEnumerator() => _links.AsReadOnly().GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public int Count => _links.Length;
}

public record DefinitionNode(
    string Path,
    DefinitionNode[] Include,
    Definition[] Master,
    Definition[] Shared,
    string[] Ignore,
    string[] Pointer,
    string[] Notes)
{
    public string[] Match { get; init; } = [];
    public Definition[] Passenger { get; init; } = [];
    public static readonly DefinitionNode Empty = new(string.Empty, [], [], [], [], [], []);
}

public partial class Definition
{
    [GeneratedRegex(@"^(?<args>.*?)\s*\(\>\s*(?<name>[^,\)]+)\s*(?:,\s*(?<units>[^\)]+))?\s*\)$", RegexOptions.CultureInvariant)]
    private static partial Regex SetRegex();
    
    private readonly string? _set;
    // The set: text as written in the profile.
    public string? SetText => _set;
    public bool Shared { get; init; }
    // Not shared: from whoever has the engines, who may be somebody else than the pilot in control.
    public bool Engine { get; init; }
    // The part of the cockpit it belongs to: a crew role may be allowed some of them only.
    public CrewArea Area { get; internal set; } = CrewArea.Other;
    // From passenger:, or listed there as well.
    public bool Passenger { get; internal set; }
    // Not shared: SetText runs on this PC, with this PC's own value.
    public bool Local { get; init; }
    // With Local: pic, other, host or guest. Null: every PC.
    public string? Only { get; init; }

    /// <summary>Does this PC run the local: line? A word it doesn't know runs nowhere.</summary>
    public bool RunsHere(bool inControl, bool host) => Only switch
    {
        null or "" => true,
        "pic" => inControl,
        "other" => !inControl,
        "host" => host,
        "guest" => !host,
        _ => false
    };
    public string Get { get; init; }
    public string Units { get; init; }
    public string? Skip { get; init; }
    // The guard that has to be open before this button takes a value.
    public string? Guard { get; init; }
    // What makes a prepared value the real one: run after the clicks of a correction.
    public string? Then { get; init; }
    public bool Repair { get; init; }
    public bool Follow { get; init; }
    // The cockpit keys that lead to this followed value, by how their names start.
    public string? Keys { get; init; }
    public double Steps { get; init; }
    public double Wait { get; init; }
    public string? When { get; init; }
    public bool Session { get; init; }
    // At the check the pilot in control's value wins (the aircraft changes it by itself too).
    public bool Pic { get; init; }
    // Shared by both on the ground, the pilot in control's alone in the air.
    public bool FlyingPic { get; init; }
    // Only compared between the PCs and logged, never sent as a change or written.
    public bool Watch { get; init; }
    // With Watch: a lasting difference is fixed, the entry typed last wins.
    public bool Entry { get; init; }
    // With Watch: compared without the margin for worked-out values.
    public bool Exact { get; init; }
    // With Watch: the typed field this belongs to, a lasting difference is typed again.
    public string? Retype { get; init; }
    // Only sent when it changes: never matched at load-in, checked or sent again.
    public bool LiveOnly { get; internal set; }
    // A result's inputs, applied again from the pilot in control when the result differs.
    public string[] Fix { get; init; } = [];

    public Definition(bool shared, string get, string? set, string? skp, bool repair = false)
    {
        Shared = shared;
        Repair = repair;
        var parts = get.Split(',');
        Get = parts[0].Trim();
        Units = parts.Length > 1 
            ? parts[1].Trim() 
            : Get.Length > 0 && (Get[0] == 'K' || Get[0] == 'H')
                ? string.Empty 
                : "Number";
        _set = set?.Trim();
        Skip = skp?.Trim();
    }

    public string Set(object value, object current) => Evaluate(value, current) ?? string.Empty;

    /// <returns>Empty: the rule says to do nothing with this value. Null: the rule can't be read.</returns>
    private string? Evaluate(object value, object current)
    {
        var valueStr = Convert.ToString(value, CultureInfo.InvariantCulture);
        // current = Math.Round(Convert.ToDouble(current), 15);
        // value = Math.Round(Convert.ToDouble(value), 15);
        // if (_set == null) return $"{Convert.ToDouble(value).ToString("G15", CultureInfo.InvariantCulture)} (>{Get})";
        if (_set == null) return !string.IsNullOrWhiteSpace(Units) ? $"{valueStr} (>{Get}, {Units})" : $"{valueStr} (>{Get})";
        
        // var set = _set;
        if (_set.IndexOfAny(['\'', '`', '?', '{', '}'])  >= 0)
        {
            try
            {
                var engine = new Engine().SetValue("value", value).SetValue("current", current);
                return engine.Evaluate(_set).AsString();
            }
            catch (Exception e)
            {
                Log.Error(e, "[Definitions] Unable to parse event expression {Name}", _set);
                return null;
            }
        }
        
        if (_set.StartsWith('(')) return $"{valueStr} {_set}";

        return _set;
    }

    public string ParseSet(object value, object current, out string sUnits, out object[] values)
    {
        var read = Evaluate(value, current);
        if (_set != null && read != null && string.IsNullOrWhiteSpace(read))
        {
            sUnits = Units;
            values = [];          // not this value: nothing is written
            return Get;
        }
        var exp = read ?? string.Empty;

        var m = SetRegex().Match(exp);
        if (!m.Success)
        {
            sUnits = Units;
            values = [value];
            return Get;
        }

        var set = m.Groups["name"].Value.Trim();
        sUnits = m.Groups["units"].Value.Trim();
        values = m.Groups["args"].Value
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Trim())
            .Select(ParseParam)
            .Reverse()
            .ToArray();
        if (values.Length == 0) values = [value];
        
        if (set.Length > 2 && set[0] == 'K' && set[1] == ':' && set[3] == ':')
            set = $"K:{set[4..]}";
        
        return set;
        
        object ParseParam(string p) => uint.TryParse(p, out var ui)
            ? ui
            : int.TryParse(p, out var i)
                ? i
                : double.TryParse(p, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)
                    ? d
                    : 0;
    }

    /// Applies an incoming value to the sim. Used for updates received from a peer and for local playback.
    /// Updates from a peer are registered with Skip so the change they cause is not sent straight back out.
    private static bool Same(object value, object? current) => current != null && Simulation.Skip.Same(value, current);

    // Something that happens, not something that is: nothing to compare, and nothing to bring to a pilot who joins
    // later.
    public bool IsEvent => Get.Length > 2 && Get[1] == ':' && Get[0] is 'H' or 'K';

    // Other events a set: runs: they come back from the simulator like a pilot's own.
    [GeneratedRegex(@"\(>\s*([HK]:[^,)\s]+)")]
    private static partial Regex EventRegex();
    public IEnumerable<string> Events(string? set) => EventRegex().Matches(set ?? "").Select(m => m.Groups[1].Value);

    // The variables a correction with Then moves: its clicks aren't this pilot's.
    [GeneratedRegex(@"\(>\s*(L:[^,)]+)")]
    private static partial Regex WrittenRegex();
    public IEnumerable<string> Moves => Then == null ? [] : WrittenRegex().Matches(SetText + " " + Then).Select(m => m.Groups[1].Value.Trim()).Distinct();

    // The buttons its set: presses, "1 (>L:X)".
    [GeneratedRegex(@"(?<![\d.\-])1\s+\(>\s*(L:[^,)\s]+)")]
    private static partial Regex PressedRegex();
    public IEnumerable<string> Presses => PressedRegex().Matches(SetText ?? "").Select(m => m.Groups[1].Value);

    // True for a press-style entry (its set writes only when the value is 1, or similar): such values are never
    // resent or repaired, or a press would be repeated.
    public bool Conditional => _set != null && _set.Contains('?');

    // A knob that only takes clicks: shared by value and clicked on the other PC until it matches.
    public bool Chased => Shared && !Repair && !Watch && !Follow && Steps > 0;

    // The set: doesn't look at the value and runs an event: every run changes the control over.
    internal bool AlwaysThePress => !IsEvent && SetText is { } set && !set.Contains("value") && !Conditional
        && AnyPress().IsMatch(set);
    [GeneratedRegex(@"^\s*\d+\s*\(>\s*[KB]:")]
    private static partial Regex AnyPress();

    // A spring-loaded button: 1 presses it, 0 does nothing.
    private bool IsPress(object value)
    {
        try { return value is not string && Convert.ToDouble(value) == 1 && string.IsNullOrWhiteSpace(Set(0.0, value)); }
        catch (Exception) { return false; }
    }

    public void ApplyTo(SimClient sim, object value, object? current, bool fromPeer)
    {
        if (!Shared)
        {
            var set = ParseSet(value, current ?? value, out var units, out var values);
            if (values.Length == 0) return;
            sim.Set(set, units, values);
        }
        else
        {
            if (value is string) return;      // text must not become part of a command
            var expression = Set(value, current ?? value);
            if (string.IsNullOrWhiteSpace(expression)) return;
            if (expression.Contains(">K:#"))
            {
                var set = ParseSet(value, current ?? value, out var units, out var values);
                if (values.Length == 0) return;
                if (fromPeer && !Same(value, current)) Simulation.Skip.Next(Get, value);
                sim.Set(set, units, values);
            }
            else
            {
                if ((expression.Contains(">K:") || expression.Contains(">B:"))
                    && expression.Contains("TOGGLE", StringComparison.OrdinalIgnoreCase)
                    && value.Equals(current)) return;
                // A set: that is the same press whatever the value (a switch that changes over): there already,
                // nothing to press.
                if (fromPeer && AlwaysThePress && Same(value, current)) return;
                // An event comes back every time it's run, the same value twice too: each one is counted. Without
                // that the second press of the same key went back and forth between the two PCs.
                if (fromPeer && IsEvent) Simulation.Skip.Next(Get);
                // Only a change is echoed: the same value again (a resend, the 30-second check) isn't.
                else if (fromPeer && !Same(value, current)) Simulation.Skip.Next(Get, value, press: IsPress(value));
                sim.Execute(expression);
            }
        }
    }
}

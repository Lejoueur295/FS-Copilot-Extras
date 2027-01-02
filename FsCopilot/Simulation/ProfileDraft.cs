namespace FsCopilot.Simulation;

using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

/// <summary>
/// A first profile for an aircraft, from its cockpit files: every switch that can be clicked, the variable that holds its position,
/// and what a click writes. It is a draft: what it couldn't be sure of says so, and somebody has to try it with two people.
///
/// Only reads. Files that are encrypted or compiled into a .wasm have nothing to read, and the draft says that too.
/// </summary>
internal sealed partial class ProfileDraft
{
    internal enum How { Own, Also, Steps, Press, Event, Sim, Unsure, Tried, Seen }
    internal sealed record Control(string Id, string Get, string? Set, How Way, string Tip);

    public readonly List<Control> Controls = [];
    public readonly List<string> Files = [], Unread = [];
    /// <summary>Everything else that can be clicked, and why there is no line for it. Nothing is left out without a word.</summary>
    public readonly List<(string Id, string Tip, string Why)> Left = [];
    /// <summary>Building blocks the cockpit uses that are in none of the folders: another package has them.</summary>
    public readonly SortedSet<string> Missing = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Variables that move something without a click on it: doors, seats, a lever worked by the keyboard, and every needle too.</summary>
    public readonly SortedDictionary<string, string> Moving = new(StringComparer.OrdinalIgnoreCase);
    public int Clickable { get; private set; }
    /// <summary>Every name the clickable things have to do with.</summary>
    internal readonly HashSet<string> Mentioned = new(StringComparer.OrdinalIgnoreCase);

    private readonly CockpitFiles _cockpit = new();
    private List<CockpitFiles.Part> _parts => _cockpit.Parts;

    /// <summary>The folders of the aircraft, and the simulator's own building blocks (fs-base-aircraft-common) when they are here.</summary>
    public static ProfileDraft Read(IReadOnlyList<string> folders, string? simulator = null)
    {
        var draft = new ProfileDraft();
        var docs = new List<XDocument>();
        foreach (var (file, text) in Texts(folders, draft.Unread))
        {
            if (Compiled().IsMatch(text)) { draft.Files.Add(file); draft.ReadCompiled(text); continue; }
            try { docs.Add(XDocument.Parse(CockpitFiles.Mend(text))); draft.Files.Add(file); }
            catch (System.Xml.XmlException) { draft.Unread.Add(file); }
        }
        var sim = new List<XDocument>();
        if (simulator is not null)
            foreach (var (_, text) in Texts([simulator], []))
                try { sim.Add(XDocument.Parse(CockpitFiles.Mend(text))); } catch (System.Xml.XmlException) { /* one block less */ }
        draft._cockpit.Read(docs, sim);
        draft.Missing.UnionWith(draft._cockpit.Missing);
        draft.Work();
        return draft;
    }
    public static ProfileDraft Read(params string[] folders) => Read(folders, null);

    private static IEnumerable<(string File, string Text)> Texts(IEnumerable<string> folders, List<string> unread)
    {
        var seen = new HashSet<string>();
        foreach (var file in folders.SelectMany(folder => Directory.EnumerateFiles(folder, "*.xml", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }))
                     .Where(f => Cockpit().IsMatch(f)).Order(StringComparer.OrdinalIgnoreCase))
        {
            string text;
            try { text = File.ReadAllText(file); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { unread.Add(file); continue; }
            if (seen.Add(text)) yield return (file, text);      // not the same file again for another model
        }
    }

    [GeneratedRegex(@"[\\/](model|model\.[^\\/]*|ModelBehaviorDefs)[\\/](.*[\\/])?[^\\/]+\.xml$", RegexOptions.IgnoreCase)]
    private static partial Regex Cockpit();
    [GeneratedRegex(@"<\d{6,}>")]
    private static partial Regex Compiled();
    private static IEnumerable<string> Written(string code) => Write().Matches(code).Select(m => m.Groups[1].Value.Trim());
    [GeneratedRegex(@"\(\s*>\s*((?:L|K|B|H):[^,()#]+)(?:,[^()]*)?\)", RegexOptions.IgnoreCase)]
    private static partial Regex Write();

    // ---- compiled by the 2024 tools: every line of code complete, no templates left -------------

    private void ReadCompiled(string text)
    {
        var lines = Line().Matches(text).DistinctBy(m => m.Groups[1].Value).ToDictionary(m => m.Groups[1].Value, m => System.Net.WebUtility.HtmlDecode(m.Groups[2].Value));
        // Every control has an entry with the numbers of its lines of code.
        IEnumerable<string> Code(string block) => Ref().Matches(block).Select(r => lines.GetValueOrDefault(r.Groups[1].Value)).OfType<string>().Where(c => c.Contains("(>"));
        // What the mouse does stands apart, under the number of the same component.
        var mice = Rect().Matches(text).ToLookup(m => m.Groups[1].Value, m => m.Groups[2].Value);
        var done = new HashSet<string>();
        foreach (Match m in Event().Matches(text))
        {
            var part = new CockpitFiles.Part("B:" + m.Groups[2].Value);
            _parts.Add(part);
            part.Clicks.AddRange(Code(m.Groups[3].Value));
            done.Add(m.Groups[1].Value);
            part.Clicks.AddRange(mice[m.Groups[1].Value].SelectMany(Code));
        }
        foreach (var mouse in mice.Where(g => !done.Contains(g.Key)))
        {
            var part = new CockpitFiles.Part("click spot " + mouse.Key);
            part.Clicks.AddRange(mouse.SelectMany(Code));
            _parts.Add(part);
        }
    }
    [GeneratedRegex(@"<(\d{6,})>([^<]*)</\1>")]
    private static partial Regex Line();
    [GeneratedRegex(@"<InputEvent OwnerID=""(\d+)"" ID=""([^""]+)""[^>]*>(.*?)</InputEvent>", RegexOptions.Singleline)]
    private static partial Regex Event();
    [GeneratedRegex(@"<MouseRect OwnerID=""(\d+)""[^>]*>(.*?)</MouseRect>", RegexOptions.Singleline)]
    private static partial Regex Rect();
    [GeneratedRegex(@"StringID=""(\d+)""")]
    private static partial Regex Ref();

    // ---- what the running simulator says ---------------------------------------------------------

    /// <summary>The draft was made with the aircraft loaded: what was asked there.</summary>
    public bool InSim { get; private set; }
    /// <summary>Names for somebody to look through: they aren't shared until the # is taken away.</summary>
    public readonly List<(string Get, string? Set, string Note)> Maybe = [];

    internal bool Has(string name) => Controls.Any(c => c.Get.Equals(name, StringComparison.OrdinalIgnoreCase) || c.Id.Equals(name, StringComparison.OrdinalIgnoreCase));

    /// <summary>The two numbers of an up/down click, and where they are sent.</summary>
    internal static (double Up, double Down, string To)? Numbers(Control c) => c.Set is { } set && UpDown().Match(set) is { Success: true } m
        ? (double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture), m.Groups[3].Value) : null;
    [GeneratedRegex(@"value > current \? (-?[\d.]+) : (-?[\d.]+)\} \(>([^)]+)\)")]
    private static partial Regex UpDown();

    /// <summary>The direction was tried: no need to check it any more.</summary>
    public void Tried(Control c, double up, double down)
    {
        var at = Controls.IndexOf(c);
        if (at >= 0 && Numbers(c) is { } n) Controls[at] = c with { Set = Step(up, down, n.To), Way = How.Tried };
    }

    /// <summary>Takes in what was seen while the switches were clicked, and the input events the aircraft has.</summary>
    public void Learn(CockpitWatch seen, IEnumerable<string> events)
    {
        InSim = true;
        var (sure, maybe) = seen.Found();
        // Without a single file to read there is nothing that an event could be a second name for.
        var blind = Controls.Count == 0;
        var clicked = seen.Events();
        foreach (var e in clicked.Keys.Concat(events).Distinct(StringComparer.OrdinalIgnoreCase).Where(e => !Has(e)).ToArray())
        {
            var with = clicked.GetValueOrDefault(e);
            // Its variable is in here already, or is about to be: one of the two is enough.
            if (with is not null && with.Any(sure.Contains)) Maybe.Add((e, $"(>{e}_Set)", "the same click as " + string.Join(", ", with)));
            else if (blind || with is not null) Controls.Add(new(e, e, $"(>{e}_Set)", How.Event, ""));
            else Maybe.Add((e, $"(>{e}_Set)", "an event of this aircraft that wasn't clicked"));
        }
        foreach (var n in sure.Where(n => !Has(n))) Controls.Add(new("", n, null, How.Seen, ""));
        foreach (var n in maybe.Where(n => !Has(n))) Maybe.Add((n, null, "changed together with others"));
    }

    // ---- what a click does ---------------------------------------------------------------------

    private static readonly string[] Mouse = ["WheelUp", "WheelDown", "LeftSingle", "RightSingle", "LeftRelease"];

    private void Work()
    {
        // Written by many switches with a number each: it says which one was clicked, it isn't the position of any of them.
        var common = _parts.SelectMany(p => p.Clicks.SelectMany(Written).Distinct(StringComparer.OrdinalIgnoreCase))
            .GroupBy(w => w, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() >= 6).Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var have = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var p in _parts)
        {
            if (p.Clicks.Count + p.Sets.Count + p.Blocks.Count == 0)
            {
                foreach (var x in p.Shows.Where(x => x.StartsWith("L:", StringComparison.OrdinalIgnoreCase) && Useful(x))) Moving.TryAdd(x, p.Id);
                continue;
            }
            Clickable++;
            var before = Controls.Count;
            var again = false;
            void Add(string get, string? set, How way) { if (have.Add(get)) Controls.Add(new(p.Id, get, set, way, p.Tip)); else again = true; }

            var writes = p.Clicks.SelectMany(Written).Concat(p.Sets).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            Mentioned.UnionWith(writes); Mentioned.UnionWith(p.Shows); Mentioned.Add(p.Id);
            // Shown and clicked: that is its position, whatever its name looks like.
            var shows = p.Shows.Where(x => Useful(x) || !x.Contains('#') && !Picture().IsMatch(x) && writes.Contains(x, StringComparer.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            // A variable many switches write is still the position of each that also shows it: circuit breakers, one bit each.
            var mine = writes.Where(w => w.StartsWith("L:", StringComparison.OrdinalIgnoreCase) && (Useful(w) || shows.Contains(w, StringComparer.OrdinalIgnoreCase)) &&
                (!common.Contains(w) || p.Id.StartsWith("B:") || shows.Contains(w, StringComparer.OrdinalIgnoreCase))).ToArray();
            if (p.Id.StartsWith("B:"))
            {
                foreach (var w in mine) Add(w, null, How.Own);
                if (mine.Length == 0) Add(p.Id, $"(>{p.Id}_Set)", How.Event);
            }
            else
            {
                var both = mine.Intersect(shows, StringComparer.OrdinalIgnoreCase).ToArray();
                foreach (var w in both) Add(w, null, How.Own);
                // The position in one variable, the click in another: what has to be written there, from trying it.
                if (both.Length == 0 && shows.FirstOrDefault(x => x.StartsWith("L:", StringComparison.OrdinalIgnoreCase)) is { } state && Try(p, state, common) is { } way)
                {
                    // A handle that turns and can be pulled: the buttons for one, the wheel for the other.
                    var (states, pairs) = (shows.Where(x => x.StartsWith("L:", StringComparison.OrdinalIgnoreCase)).ToArray(), Pairs(p, common));
                    if (states.Length > 1 && states.Length == pairs.Count) for (var i = 0; i < pairs.Count; i++) Add(states[i], pairs[i], How.Steps);
                    else Add(state, way.Set, way.Way);
                }
                else if (both.Length == 0 && Light(p) is { } light)
                    Add($"A:LIGHT POTENTIOMETER:{light}, percent", $"\"`${{value}} {light} (>K:2:LIGHT_POTENTIOMETER_SET)`\"", How.Sim);
                else if (both.Length == 0 && shows.FirstOrDefault(x => x.StartsWith("A:", StringComparison.OrdinalIgnoreCase)) is { } sim && Try(p, sim, common) is { } how)
                    Add($"{sim}, {p.Units.GetValueOrDefault(sim, "number")}", how.Set, How.Sim);
                foreach (var w in mine.Except(both, StringComparer.OrdinalIgnoreCase))
                    Add(w, null, both.Length > 0 ? How.Also : shows.Length == 0 ? How.Press : How.Unsure);
            }
            // Only an event with a name of its own: the simulator keeps its position.
            if (Controls.Count == before && !again)
                foreach (var b in writes.Where(w => w.StartsWith("B:", StringComparison.OrdinalIgnoreCase)).Select(w => Ending().Replace(w, "")).Distinct(StringComparer.OrdinalIgnoreCase))
                    Add(b, $"(>{b}_Set)", How.Event);
            if (Controls.Count > before || again) continue;
            var events = writes.Where(w => "KHB".Contains(char.ToUpperInvariant(w[0])) || common.Contains(w)).ToArray();
            Left.Add((p.Id, p.Tip, events.Length > 0 ? "only sends " + string.Join(", ", events.Take(3)) + ", and shows no position"
                : p.Blocks.Count > 0 && p.Clicks.Count == 0 ? "worked by the simulator's own " + p.Blocks[0]
                : p.Clicks.Any(c => c.Contains('#')) ? "its variable's name isn't in the files"
                : "only moves something on this PC"));
        }
    }

    [GeneratedRegex(@"_(Inc|Dec|Set|Toggle|On|Off|Push)$", RegexOptions.IgnoreCase)]
    private static partial Regex Ending();

    // What each movement of the mouse sends.
    private static Dictionary<string, (string To, double? Value)> Did(CockpitFiles.Part p, HashSet<string> common)
    {
        var did = new Dictionary<string, (string To, double? Value)>();
        foreach (var mouse in Mouse.Where(x => p.Mouse.Trim('+').Length == 0 || p.Mouse.Contains(x, StringComparison.OrdinalIgnoreCase)))
            foreach (var click in p.Clicks)
            {
                var code = new CockpitCode(click);
                if (!code.Run(mouse)) continue;
                var (name, value) = code.Writes.LastOrDefault(w => w.Name.StartsWith("K:", StringComparison.OrdinalIgnoreCase) || common.Contains(w.Name));
                if (name is not null) did.TryAdd(mouse, (name, value));
            }
        return did;
    }
    private static string N(double? v) => v?.ToString(CultureInfo.InvariantCulture) ?? "";

    // One number up and one down.
    private static List<string> Pairs(CockpitFiles.Part p, HashSet<string> common)
    {
        var (did, pairs) = (Did(p, common), new List<string>());
        foreach (var (up, down) in new[] { ("RightSingle", "LeftSingle"), ("WheelUp", "WheelDown") })
            if (did.TryGetValue(up, out var u) && did.TryGetValue(down, out var d) && u.To == d.To && u.Value is not null && d.Value is not null && u.Value != d.Value)
                pairs.Add(Step(u.Value.Value, d.Value.Value, u.To));
        return pairs;
    }
    private static string Step(double up, double down, string to) => $"\"`${{value > current ? {N(up)} : {N(down)}}} (>{to})`\"";

    private static (string Set, How Way)? Try(CockpitFiles.Part p, string state, HashSet<string> common)
    {
        if (Pairs(p, common) is [var first, ..]) return (first, How.Steps);
        if (!Did(p, common).TryGetValue("LeftSingle", out var press)) return null;
        return Did(p, common).TryGetValue("LeftRelease", out var let) && let.To == press.To && let.Value is not null && press.Value is not null && let.Value != press.Value
            ? (Step(press.Value.Value, let.Value.Value, press.To), How.Steps)
            : ($"\"{$"{N(press.Value)} (>{press.To})".Trim()}\"", How.Press);
    }

    // A knob for the lights that shows nothing: the simulator has its position under the same number.
    private static string? Light(CockpitFiles.Part p) => p.Clicks.Select(c => Dimmer().Match(c)).Where(m => m.Success)
        .Select(m => m.Groups[1].Value + m.Groups[2].Value).Distinct().ToArray() is [var one] ? one : null;
    [GeneratedRegex(@"(?:\b(\d+)\s*\(\s*>\s*K:2:LIGHT_POTENTIOMETER_SET\s*\)|\(\s*>\s*K:LIGHT_POTENTIOMETER_(\d+)_SET\s*[,)])", RegexOptions.IgnoreCase)]
    private static partial Regex Dimmer();

    // Names of things that only move a picture on this PC, or belong to one pilot's view.
    private static bool Useful(string name) => name.Length > 2 && !name.Contains('#') && name[2] != '_' && !Inner().IsMatch(name) && !Picture().IsMatch(name);
    // A button going in and out again, or something held with the mouse: never, even when it is shown and clicked.
    [GeneratedRegex(@"PUSH_ANIM|_VR_|BEINGDRAGGED", RegexOptions.IgnoreCase)]
    private static partial Regex Picture();
    [GeneratedRegex(@"TOOLTIP|CAMERA|HIGHLIGHT|_ANIM$|_ANIM_|ANIM_TIME|_FRAME$|SOUND|MOUSE|XMLVAR_.*(TIME|PREV|LAST)|_TIMER$", RegexOptions.IgnoreCase)]
    private static partial Regex Inner();

    // ---- the file ------------------------------------------------------------------------------

    public string Yaml(string aircraft)
    {
        var s = new StringBuilder();
        void L(string line = "") => s.Append(line).Append('\n');
        L($"# DRAFT for {aircraft}, made from its cockpit files{(InSim ? " and from the running simulator" : "")}. Not tried with two people.");
        L("# Try it with two people, switch by switch, and take out what isn't right. Then take this note out.");
        L($"# {Clickable} things can be clicked: {Clickable - Left.Count} are in here, {Left.Count} are not. Those are at the end, each with the reason.");
        foreach (var f in Unread) L($"# COULDN'T BE READ: {Path.GetFileName(f)}");
        if (Missing.Count > 0) L($"# NOT COMPLETE: it uses parts of another package. Give that folder too. ({string.Join(", ", Missing.Take(6))}{(Missing.Count > 6 ? ", ..." : "")})");
        L("# Not in here, because the files don't say it: who flies (throttles, flaps, trim), screens, fuel and payload.");
        L();
        L("shared:");
        void Group(string title, params How[] ways)
        {
            var some = Controls.Where(c => ways.Contains(c.Way)).ToArray();
            if (some.Length == 0) return;
            L($"  # --- {title} ({some.Length}) ---");
            foreach (var c in some)
            {
                var tip = c.Id.StartsWith("B:") && c.Get != c.Id ? c.Id : Clean(c.Tip);
                L($"  - get: {c.Get}{(tip.Length > 0 ? " # " + tip : "")}");
                if (c.Set is not null) L($"    set: {c.Set}");
            }
            L();
        }
        Group("The click writes the switch's own variable", How.Own);
        Group("Changed in the simulator when it was clicked: CHECK that it is the switch, not what the switch does", How.Seen);
        Group("Written by the same clicks", How.Also);
        Group("The click says up or down, and which is which was tried in the simulator", How.Tried);
        Group("The click says up or down: CHECK THE DIRECTION, and swap the two numbers where it is wrong", How.Steps);
        Group("Buttons", How.Press);
        Group("The simulator's own: CHECK, an event that only switches over can end up the wrong way round", How.Sim);
        Group("Only known to the simulator as an event", How.Event);
        Group("NOT SURE: the click writes this, the switch shows something else", How.Unsure);
        if (Maybe.Count > 0) L($"# --- SEEN IN THE SIMULATOR ({Maybe.Count}): take the # away for those that belong in here ---");
        foreach (var (name, set, note) in Maybe) { L($"#  - get: {name} # {note}"); if (set is not null) L($"#    set: {set}"); }
        var moving = Moving.Where(m => !Controls.Any(c => c.Get.Equals(m.Key, StringComparison.OrdinalIgnoreCase))).ToArray();
        if (moving.Length > 0) L($"# --- MOVES WITHOUT A CLICK ({moving.Length}): doors, seats and levers belong in here, needles don't. Take the # away for those that do ---");
        foreach (var (name, id) in moving) L($"#  - get: {name}{(id.Length > 0 ? " # " + Clean(id) : "")}");
        if (Left.Count > 0) L($"# --- NOT MAPPED ({Left.Count}) ---");
        foreach (var (id, tip, why) in Left) L($"#   {id}{(Clean(tip) is { Length: > 0 } t ? $" ({t})" : "")}: {why}");
        return s.ToString();
    }
    private static string Clean(string tip) => Regex.Replace(tip, @"[^\w \-/&().,+]", " ").Trim() is { Length: > 60 } t ? t[..60] : Regex.Replace(tip, @"[^\w \-/&().,+]", " ").Trim();
}

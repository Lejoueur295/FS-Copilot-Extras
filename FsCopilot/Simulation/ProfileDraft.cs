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
    internal enum How { Own, Also, Steps, Press, Event, Sim, Unsure }
    internal sealed record Control(string Id, string Get, string? Set, How Way, string Tip);

    public readonly List<Control> Controls = [];
    public readonly List<string> Files = [], Unread = [];
    /// <summary>Everything else that can be clicked, and why there is no line for it. Nothing is left out without a word.</summary>
    public readonly List<(string Id, string Tip, string Why)> Left = [];
    /// <summary>Building blocks the cockpit uses that are in none of the folders: another package has them.</summary>
    public readonly SortedSet<string> Missing = new(StringComparer.OrdinalIgnoreCase);
    public int Clickable { get; private set; }
    /// <summary>Every name the clickable things have to do with.</summary>
    internal readonly HashSet<string> Mentioned = new(StringComparer.OrdinalIgnoreCase);

    private sealed class Part(string id)
    {
        public readonly string Id = id;
        public string Tip = "";
        public readonly List<string> Shows = [];       // variables that hold its position
        public readonly List<string> Clicks = [];      // code of the mouse
        public readonly List<string> Sets = [];        // variables a standard template writes by itself
        public readonly List<string> Blocks = [];      // templates of the simulator that can be clicked
        public readonly Dictionary<string, string> Units = new(StringComparer.OrdinalIgnoreCase);
        public string Mouse = "";                      // the clicks it takes, when it says so
    }

    private readonly Dictionary<string, XElement> _templates = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Part> _parts = [];

    public static ProfileDraft Read(params string[] folders)
    {
        var draft = new ProfileDraft();
        var seen = new HashSet<string>();
        var docs = new List<XDocument>();
        foreach (var file in folders.SelectMany(folder => Directory.EnumerateFiles(folder, "*.xml", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }))
                     .Where(f => Cockpit().IsMatch(f)).Order(StringComparer.OrdinalIgnoreCase))
        {
            string text;
            try { text = File.ReadAllText(file); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { draft.Unread.Add(file); continue; }
            if (!seen.Add(text)) continue;                      // the same file for another model
            if (Compiled().IsMatch(text)) { draft.Files.Add(file); draft.ReadCompiled(text); continue; }
            try { docs.Add(XDocument.Parse(Mend(text))); draft.Files.Add(file); }
            catch (System.Xml.XmlException) { draft.Unread.Add(file); }
        }
        foreach (var t in docs.SelectMany(d => d.Descendants("Template")))
            if ((string?)t.Attribute("Name") is { } name) draft._templates.TryAdd(name, t);
        foreach (var doc in docs)
            foreach (var behaviors in doc.Root!.Name.LocalName == "ModelBehaviors" ? [doc.Root] : doc.Descendants("Behaviors"))
                draft.Walk(behaviors, new(StringComparer.OrdinalIgnoreCase), null, 0);
        draft.Work();
        return draft;
    }

    [GeneratedRegex(@"[\\/](model[^\\/]*|ModelBehaviorDefs([\\/].*)?)[\\/][^\\/]+\.xml$", RegexOptions.IgnoreCase)]
    private static partial Regex Cockpit();
    // The simulator takes what an XML reader doesn't: "<MouseFlags>..</MOUSEFLAGS>", a bare "&", "--" in a comment.
    private static string Mend(string text) => Ends().Replace(LooseAnd().Replace(Comment().Replace(text, ""), "&amp;"),
        m => m.Groups[1].Value.Equals(m.Groups[3].Value, StringComparison.OrdinalIgnoreCase) ? $"<{m.Groups[1].Value}>{m.Groups[2].Value}</{m.Groups[1].Value}>" : m.Value);
    [GeneratedRegex(@"<(\w+)>([^<]*)</(\w+)>")]
    private static partial Regex Ends();
    [GeneratedRegex(@"<!--.*?-->", RegexOptions.Singleline)]
    private static partial Regex Comment();
    [GeneratedRegex(@"&(?!(?:[a-zA-Z]+|#\d+|#x[0-9a-fA-F]+);)")]
    private static partial Regex LooseAnd();
    [GeneratedRegex(@"<\d{6,}>")]
    private static partial Regex Compiled();

    // ---- written by hand: components, templates, parameters ----------------------------------

    private void Walk(XElement at, Dictionary<string, string> env, Part? part, int deep)
    {
        if (deep > 24) return;
        foreach (var e in at.Elements())
            switch (e.Name.LocalName)
            {
                case "Template" or "Macro" or "ParametersFn": break;
                case "Component":
                {
                    var own = new Part(Fill((string?)e.Attribute("ID") ?? (string?)e.Attribute("id") ?? "", env));
                    _parts.Add(own);
                    Walk(e, new(env, env.Comparer), own, deep + 1);
                    break;
                }
                case "DefaultTemplateParameters" or "Parameters":
                    Given(e, env, 0);
                    break;
                // Written out without a template.
                case "MouseRect" when part is not null:
                    part.Mouse += "+" + Fill(e.Descendants().FirstOrDefault(x => x.Name.LocalName.Equals("MouseFlags", StringComparison.OrdinalIgnoreCase))?.Value ?? "", env);
                    foreach (var c in e.Elements().Where(x => x.Name.LocalName.Equals("CallbackCode", StringComparison.OrdinalIgnoreCase))) part.Clicks.Add(Fill(c.Value, env));
                    foreach (var k in e.Elements("EventID")) part.Clicks.Add($"(>K:{Fill(k.Value, env)})");
                    break;
                case "Animation" when part is not null:
                    foreach (var c in e.Descendants("Code")) Show(part, Fill(c.Value, env));
                    break;
                case "OverrideTemplateParameters":
                    foreach (var p in e.Elements()) if (Value(p, env) is { } v) env[p.Name.LocalName] = v;
                    break;
                case "Condition":
                {
                    var (yes, no) = (e.Element("True"), e.Element("False"));
                    var valid = Valid(e, env);
                    if (yes is null && no is null) { if (valid) Walk(e, env, part, deep + 1); }
                    else if ((valid ? yes : no) is { } way) Walk(way, env, part, deep + 1);
                    break;
                }
                case "Switch":
                {
                    var found = e.Elements("Case").FirstOrDefault(c => Valid(c, env, (string?)e.Attribute("Param"))) ?? e.Element("Default");
                    if (found is not null) Walk(found, env, part, deep + 1);
                    break;
                }
                case "UseTemplate":
                {
                    var given = new Dictionary<string, string>(env.Comparer);
                    foreach (var p in e.Elements()) if (Value(p, env) is { } v) given[p.Name.LocalName] = v;
                    if ((string?)e.Attribute("Name") is { } name && _templates.TryGetValue(name, out var body))
                    {
                        var inside = new Dictionary<string, string>(env, env.Comparer);
                        foreach (var (k, v) in given) inside[k] = v;
                        Walk(body, inside, part, deep + 1);
                    }
                    else
                    {
                        var block = (string?)e.Attribute("Name") ?? "";
                        if (part is null) _parts.Add(part = new(given.GetValueOrDefault("NODE_ID", "")));
                        Use(part, given);
                        if (!block.StartsWith("ASOBO_", StringComparison.OrdinalIgnoreCase)) Missing.Add(block);
                        if (Hand().IsMatch(block) && !NoHand().IsMatch(block)) part.Blocks.Add(block);
                    }
                    break;
                }
                default: if (e.HasElements) Walk(e, env, part, deep + 1); break;
            }
    }

    private static void Given(XElement at, Dictionary<string, string> env, int deep)
    {
        var over = (string?)at.Attribute("Type") == "Override";
        foreach (var p in at.Elements())
            if (p.Name.LocalName == "Condition" && deep < 8)
            {
                var valid = Valid(p, env);
                if (p.Element("True") is null && p.Element("False") is null) { if (valid) Given(p, env, deep + 1); }
                else if (p.Element(valid ? "True" : "False") is { } way) Given(way, env, deep + 1);
            }
            else if ((over || !env.ContainsKey(p.Name.LocalName)) && Value(p, env) is { } v) env[p.Name.LocalName] = v;
    }

    private static bool Valid(XElement e, Dictionary<string, string> env, string? param = null)
    {
        static bool Is(string? v) => !string.IsNullOrWhiteSpace(v) && !v.Trim().Equals("false", StringComparison.OrdinalIgnoreCase);
        if ((string?)e.Attribute("Valid") is { } one) return Is(env.GetValueOrDefault(one));
        if ((string?)e.Attribute("NotEmpty") is { } full) return !string.IsNullOrWhiteSpace(env.GetValueOrDefault(full));
        if ((string?)e.Attribute("Value") is { } want && param is not null) return env.GetValueOrDefault(param)?.Trim() == want;
        if (((string?)e.Attribute("Check") ?? param) is not { } check) return true;
        var has = env.GetValueOrDefault(check);
        return (string?)e.Attribute("Match") is { } match ? has?.Trim() == match : Is(has);
    }

    private static string? Value(XElement p, Dictionary<string, string> env) => p.HasElements ? null : Fill(p.Value, env);

    private static string Fill(string text, Dictionary<string, string> env)
    {
        for (var i = 0; i < 6 && text.Contains('#'); i++)
        {
            var next = Hole().Replace(text, m => env.TryGetValue(m.Groups[1].Value, out var v) && v != m.Value ? v : m.Value);
            if (next == text || next.Length > 200_000) break;
            text = next;
        }
        return text.Trim();
    }
    [GeneratedRegex(@"#(\w+)#")]
    private static partial Regex Hole();

    // A template of the simulator itself: known by what it is given.
    private static void Use(Part part, Dictionary<string, string> given)
    {
        foreach (var (name, value) in given)
        {
            if (value.Length == 0) continue;
            if (name is "TOOLTIPID" or "TOOLTIP_TITLE" or "TOOLTIPTEXT" or "DESCR" or "TOOLTIP" && part.Tip.Length == 0 && !value.Contains('(') && !value.Contains('#')) part.Tip = value;
            if (name.Equals("MOUSEFLAGS", StringComparison.OrdinalIgnoreCase)) part.Mouse += "+" + value;
            if (Shown().IsMatch(name)) Show(part, value);
            else if (value.Contains("(>") && !NoClick().IsMatch(name)) part.Clicks.Add(value);
        }
        if (given.GetValueOrDefault("SWITCH_POSITION_VAR") is { Length: > 0 } own && !own.Contains('#') && !own.Contains('(') &&
            given.GetValueOrDefault("SWITCH_POSITION_TYPE", "L") is "L") { part.Shows.Add("L:" + own); part.Sets.Add("L:" + own); }
    }
    [GeneratedRegex(@"^(ANIM_CODE|ANIM_LVAR|POSITION_CODE|VALUE|STATE\d_TEST)$", RegexOptions.IgnoreCase)]
    private static partial Regex Shown();
    [GeneratedRegex(@"ANIM|EMISSIVE|UPDATE|VISIB|TOOLTIP|SOUND", RegexOptions.IgnoreCase)]
    private static partial Regex NoClick();

    [GeneratedRegex(@"Switch|Knob|Button|Lever|Push|Handle|Interact|MouseRect|Yoke|Wheel|Breaker", RegexOptions.IgnoreCase)]
    private static partial Regex Hand();
    [GeneratedRegex(@"EMISSIVE|ANIM|VISIB|SOUND|SEQUENCE|GEAR_|WheelFlare", RegexOptions.IgnoreCase)]
    private static partial Regex NoHand();

    private static void Show(Part part, string code)
    {
        foreach (Match m in Read().Matches(code))
        {
            var name = m.Groups[1].Value.Trim();
            part.Shows.Add(name);
            if (m.Groups[2].Value.Trim(' ', ',') is { Length: > 0 } unit) part.Units.TryAdd(name, unit);
        }
    }
    [GeneratedRegex(@"\(\s*((?:L|A|B):[^,()>#]+)(,[^()]*)?\)", RegexOptions.IgnoreCase)]
    private static partial Regex Read();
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
            var part = new Part("B:" + m.Groups[2].Value);
            _parts.Add(part);
            part.Clicks.AddRange(Code(m.Groups[3].Value));
            done.Add(m.Groups[1].Value);
            part.Clicks.AddRange(mice[m.Groups[1].Value].SelectMany(Code));
        }
        foreach (var mouse in mice.Where(g => !done.Contains(g.Key)))
        {
            var part = new Part("click spot " + mouse.Key);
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
            if (p.Clicks.Count + p.Sets.Count + p.Blocks.Count == 0) continue;
            Clickable++;
            var before = Controls.Count;
            var again = false;
            void Add(string get, string? set, How way) { if (have.Add(get)) Controls.Add(new(p.Id, get, set, way, p.Tip)); else again = true; }

            var writes = p.Clicks.SelectMany(Written).Concat(p.Sets).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            Mentioned.UnionWith(writes); Mentioned.UnionWith(p.Shows); Mentioned.Add(p.Id);
            // Shown and clicked: that is its position, whatever its name looks like.
            var shows = p.Shows.Where(x => Useful(x) || !x.Contains('#') && writes.Contains(x, StringComparer.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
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
                    Add(state, way.Set, way.Way);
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

    private static (string Set, How Way)? Try(Part p, string state, HashSet<string> common)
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
        if (did.Count == 0) return null;
        static string N(double? v) => v?.ToString(CultureInfo.InvariantCulture) ?? "";
        string Say((string To, double? Value) a) => $"{N(a.Value)} (>{a.To})".Trim();
        // Steps: one number up and one down.
        foreach (var (up, down) in new[] { ("RightSingle", "LeftSingle"), ("WheelUp", "WheelDown") })
            if (did.TryGetValue(up, out var u) && did.TryGetValue(down, out var d) && u.To == d.To && u.Value is not null && d.Value is not null && u.Value != d.Value)
                return ($"\"`${{value > current ? {N(u.Value)} : {N(d.Value)}}} (>{u.To})`\"", How.Steps);
        if (did.TryGetValue("LeftSingle", out var press))
            return did.TryGetValue("LeftRelease", out var let) && let.To == press.To && let.Value is not null && let.Value != press.Value
                ? ($"\"`${{value > current ? {N(press.Value)} : {N(let.Value)}}} (>{press.To})`\"", How.Steps)
                : ($"\"{Say(press)}\"", How.Press);
        return null;
    }

    // Names of things that only move a picture on this PC, or belong to one pilot's view.
    private static bool Useful(string name) => name.Length > 2 && !name.Contains('#') && name[2] != '_' && !Inner().IsMatch(name);
    [GeneratedRegex(@"TOOLTIP|CAMERA|HIGHLIGHT|_ANIM$|_ANIM_|ANIM_TIME|_FRAME$|SOUND|MOUSE|XMLVAR_.*(TIME|PREV|LAST)|_TIMER$", RegexOptions.IgnoreCase)]
    private static partial Regex Inner();

    // ---- the file ------------------------------------------------------------------------------

    public string Yaml(string aircraft)
    {
        var s = new StringBuilder();
        void L(string line = "") => s.Append(line).Append('\n');
        L($"# DRAFT for {aircraft}, made from its cockpit files. Not tried in the simulator.");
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
        Group("Written by the same clicks", How.Also);
        Group("The click says up or down: CHECK THE DIRECTION, and swap the two numbers where it is wrong", How.Steps);
        Group("Buttons", How.Press);
        Group("The simulator's own: CHECK, an event that only switches over can end up the wrong way round", How.Sim);
        Group("Only known to the simulator as an event", How.Event);
        Group("NOT SURE: the click writes this, the switch shows something else", How.Unsure);
        if (Left.Count > 0) L($"# --- NOT MAPPED ({Left.Count}) ---");
        foreach (var (id, tip, why) in Left) L($"#   {id}{(Clean(tip) is { Length: > 0 } t ? $" ({t})" : "")}: {why}");
        return s.ToString();
    }
    private static string Clean(string tip) => Regex.Replace(tip, @"[^\w \-/&().,+]", " ").Trim() is { Length: > 60 } t ? t[..60] : Regex.Replace(tip, @"[^\w \-/&().,+]", " ").Trim();
}

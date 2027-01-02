namespace FsCopilot.Simulation;

using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;

/// <summary>
/// The language of the cockpit files: templates with parameters, conditions, loops and functions, until only the code that runs
/// is left. The simulator's own templates are read too, when its folder is given.
/// </summary>
internal sealed class CockpitFiles
{
    /// <summary>One thing in the cockpit: what it shows and what a click on it does.</summary>
    internal sealed class Part(string id)
    {
        public readonly string Id = id;
        public string Tip = "";
        public readonly List<string> Shows = [];       // variables that hold its position
        public readonly List<string> Clicks = [];      // code of the mouse
        public readonly List<string> Sets = [];        // variables a standard template writes by itself
        public readonly List<string> Blocks = [];      // templates that can be clicked and that are in none of the folders
        public readonly Dictionary<string, string> Units = new(StringComparer.OrdinalIgnoreCase);
        public string Mouse = "";                      // the clicks it takes, when it says so

        public bool Clicked => Clicks.Any(c => c.Contains("(>")) || Sets.Count > 0;
        public void Take(Part p)
        {
            Shows.AddRange(p.Shows); Clicks.AddRange(p.Clicks); Sets.AddRange(p.Sets); Blocks.AddRange(p.Blocks);
            foreach (var (k, v) in p.Units) Units.TryAdd(k, v);
            if (Tip.Length == 0) Tip = p.Tip;
            if (p.Mouse.Trim('+').Length > 0) Mouse += "+" + p.Mouse;
        }
    }

    private sealed class Env(Dictionary<string, string> given) : Dictionary<string, string>(given, StringComparer.OrdinalIgnoreCase)
    {
        public Env() : this([]) { }
        public Env With(IEnumerable<(string Name, string Value)> more) { var e = new Env(this); foreach (var (k, v) in more) e[k] = v; return e; }
    }

    private const int Deepest = 90, MostSteps = 6_000_000;
    private readonly Dictionary<string, XElement> _templates = new(StringComparer.OrdinalIgnoreCase), _functions = new(StringComparer.OrdinalIgnoreCase),
        _events = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _macros = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _own = new(StringComparer.OrdinalIgnoreCase);     // templates of the aircraft, not the simulator's
    private int _steps;

    public readonly List<Part> Parts = [];
    /// <summary>Templates the cockpit uses that are in none of the folders.</summary>
    public readonly SortedSet<string> Missing = new(StringComparer.OrdinalIgnoreCase);

    public void Read(IReadOnlyList<XDocument> aircraft, IReadOnlyList<XDocument> simulator)
    {
        foreach (var (docs, own) in new[] { (aircraft, true), (simulator, false) })
            foreach (var e in docs.SelectMany(d => d.Descendants()))
            {
                // The aircraft's own goes before the simulator's of the same name.
                var name = ((string?)e.Attribute("Name"))?.Trim();
                switch (e.Name.LocalName)
                {
                    case "Template" when name is not null: if (_templates.TryAdd(name, e) && own) _own.Add(name); break;
                    case "ParametersFn" when name is not null: _functions.TryAdd(name, e); break;
                    case "Macro" when name is not null: _macros.TryAdd(name, e.Value); break;
                    case "InputEvent" when (string?)e.Attribute("ID") is { } id: _events.TryAdd(id, e); break;
                }
            }
        foreach (var doc in aircraft)
            foreach (var behaviors in doc.Root!.Name.LocalName == "ModelBehaviors" ? [doc.Root] : doc.Descendants("Behaviors"))
                Walk(behaviors, new(), null, 0);
    }

    // ---- what there is -------------------------------------------------------------------------

    private void Walk(XElement at, Env env, Part? part, int deep)
    {
        if (deep > Deepest) return;
        foreach (var e in Children(at, env))
            switch (e.Name.LocalName)
            {
                case "Template" or "Macro" or "ParametersFn" or "InputEvent" or "Include" or "IncludeBase" or "Material" or "Sequence": break;
                case "Component":
                {
                    var own = new Part(Fill((string?)e.Attribute("ID") ?? (string?)e.Attribute("id") ?? "", env));
                    Walk(e, new(env), own, deep + 1);
                    Keep(own, part);
                    break;
                }
                case "DefaultTemplateParameters" or "Parameters" or "OverrideTemplateParameters":
                    Given(e, env);
                    break;
                // Written out without a template.
                case "MouseRect" when part is not null:
                    foreach (var x in Children(e, env))
                        switch (x.Name.LocalName.ToUpperInvariant())
                        {
                            case "MOUSEFLAGS": part.Mouse += "+" + Fill(x.Value, env); break;
                            case "CALLBACKCODE": part.Clicks.Add(Code(x.Value, env)); break;
                            case "EVENTID": part.Clicks.Add($"(>K:{Fill(x.Value, env)})"); break;
                            case "TOOLTIPTEXT" or "TOOLTIPID" or "TOOLTIPTITLE": Named(part, Fill(x.Value, env)); break;
                        }
                    break;
                case "Animation" when part is not null:
                    foreach (var c in e.Descendants("Code")) Show(part, Code(c.Value, env));
                    break;
                case "UseInputEvent" when part is not null:
                    Event(Fill((string?)e.Attribute("ID") ?? "", env), env.With(List(e, env, 0)), part, deep + 1);
                    break;
                case "UseTemplate":
                {
                    var name = Fill((string?)e.Attribute("Name") ?? "", env).Trim();
                    var given = List(e, env, 0).ToList();
                    var inside = env.With(given);
                    // A group holds many switches: each one that is shown and clicked by itself is a thing of its own.
                    var own = new Part(inside.GetValueOrDefault("NODE_ID") is { Length: > 0 } node && !node.Contains('#') ? node
                        : inside.GetValueOrDefault("PART_ID") is { Length: > 0 } p && !p.Contains('#') ? p : part?.Id ?? "");
                    if (_templates.TryGetValue(name, out var body))
                    {
                        Walk(body, inside, own, deep + 1);
                        // Worked some way that isn't known here: what it was given says enough.
                        if (!_own.Contains(name) && !own.Clicked) Use(own, given);
                    }
                    else
                    {
                        Use(own, given);
                        if (name.Length > 0 && !name.StartsWith("ASOBO_", StringComparison.OrdinalIgnoreCase) && !name.Contains('#')) Missing.Add(name);
                        if (Hand.IsMatch(name) && !NoHand.IsMatch(name)) own.Blocks.Add(name);
                    }
                    Named(own, inside.GetValueOrDefault("TOOLTIPID") ?? inside.GetValueOrDefault("TT_DESCRIPTION") ?? "");
                    Keep(own, part);
                    break;
                }
                default: if (e.HasElements) Walk(e, env, part, deep + 1); break;
            }
    }

    // Whole by itself, or a piece of what it is in.
    private void Keep(Part p, Part? within)
    {
        if (within is null || p.Clicked && p.Shows.Count > 0) Parts.Add(p);
        else within.Take(p);
    }

    private void Event(string id, Env env, Part part, int deep)
    {
        if (deep > Deepest || !_events.TryGetValue(id, out var ev) || ev.Element("Presets") is not { } presets) return;
        foreach (var e in Children(presets, env))
            if (e.Name.LocalName == "Extend") Event(Fill((string?)e.Attribute("Target") ?? "", env), env.With(List(e, env, 0)), part, deep + 1);
            else if (e.Name.LocalName == "Preset")
            {
                var inside = new Env(env);
                foreach (var x in Children(e, inside))
                    switch (x.Name.LocalName)
                    {
                        case "Parameters" or "DefaultTemplateParameters" or "OverrideTemplateParameters": Given(x, inside); break;
                        case "Value": foreach (var c in x.Elements("Code")) Show(part, Code(c.Value, inside)); break;
                        case "Inc" or "Dec" or "Set": foreach (var c in x.Descendants("Code")) part.Clicks.Add(Code(c.Value, inside)); break;
                    }
            }
    }

    // ---- conditions, switches and loops ----------------------------------------------------------

    // What is there once the conditions are decided. A loop hands its elements over with their numbers filled in.
    private IEnumerable<XElement> Children(XElement at, Env env, int deep = 0)
    {
        if (deep > 40) yield break;
        foreach (var e in at.Elements())
        {
            if (++_steps > MostSteps) yield break;
            switch (e.Name.LocalName)
            {
                case "Condition":
                {
                    var (yes, no) = (e.Element("True"), e.Element("False"));
                    var valid = Valid(e, env);
                    if (yes is null && no is null) { if (valid) foreach (var x in Children(e, env, deep + 1)) yield return x; }
                    else if ((valid ? yes : no) is { } way) foreach (var x in Children(way, env, deep + 1)) yield return x;
                    break;
                }
                case "Switch":
                {
                    var param = (string?)e.Attribute("Param") ?? (string?)e.Attribute("param");
                    if ((e.Elements("Case").FirstOrDefault(c => Valid(c, env, param)) ?? e.Element("Default")) is { } found)
                        foreach (var x in Children(found, env, deep + 1)) yield return x;
                    break;
                }
                case "Loop" when e.Element("Setup") is { } setup && e.Element("Do") is { } work:
                {
                    var name = setup.Element("Param")?.Value.Trim() ?? "";
                    double Number(string what, double usual) => setup.Element(what) is { } n ? Sum(Fill(n.Value, env)) ?? usual : usual;
                    var (from, step, to) = (Number("From", 0), Number("Inc", 1), Number("To", 600));
                    var had = env.GetValueOrDefault(name);
                    if (step == 0) break;
                    for (var i = from; (step > 0 ? i <= to : i >= to) && Math.Abs(i - from) <= 600; i += step)
                    {
                        env[name] = N(i);
                        if (setup.Element("While") is { } wh && !wh.Elements().All(t => Test(t, env))) break;
                        foreach (var x in Children(work, env, deep + 1).ToList()) yield return x;
                    }
                    if (had is null) env.Remove(name); else env[name] = had;
                    break;
                }
                case "Test" or "Setup": break;
                default: yield return e; break;
            }
        }
    }

    private bool Valid(XElement e, Env env, string? param = null)
    {
        if (e.Element("Test") is { } test) return test.Elements().All(t => Test(t, env));
        string? A(string name) => e.Attributes().FirstOrDefault(a => a.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase)) is { } a ? Fill(a.Value, env) : null;
        if (A("IsVersion") is not null) return true;
        if (A("CheckSavedParameters") is not null) return false;
        if (A("Valid") is { } one) return Is(env.GetValueOrDefault(one));
        if (A("NotEmpty") is { } full) return !string.IsNullOrWhiteSpace(env.GetValueOrDefault(full));
        if (A("Value") is { } want && param is not null) return (env.GetValueOrDefault(param) ?? "").Trim().Equals(want.Trim(), StringComparison.OrdinalIgnoreCase);
        if ((A("Check") ?? param) is not { } check) return true;
        var has = env.TryGetValue(check, out var v) ? v : null;
        if (A("Match") is { } match) return has?.Trim().Equals(match.Trim(), StringComparison.OrdinalIgnoreCase) == true;
        // It is enough to be there: "<MOMENTARY />".
        return has is not null && !has.Trim().Equals("false", StringComparison.OrdinalIgnoreCase);
    }
    private static bool Is(string? v) => !string.IsNullOrWhiteSpace(v) && !v.Trim().Equals("false", StringComparison.OrdinalIgnoreCase);

    private bool Test(XElement t, Env env)
    {
        double[] Two() => t.Elements().Select(n => Sum(Fill(n.Value, env)) ?? 0).Concat([0d, 0d]).Take(2).ToArray();
        switch (t.Name.LocalName)
        {
            case "And": return t.Elements().All(x => Test(x, env));
            case "Or": return t.Elements().Any(x => Test(x, env));
            case "Not": return !t.Elements().All(x => Test(x, env));
            case "Arg": return Valid(t, env);
            case "Equal": { var v = t.Elements().Select(n => Fill(n.Value, env).Trim()).ToArray(); return v.Length == 2 && (v[0] == v[1] || Sum(v[0]) is { } a && Sum(v[1]) == a); }
            case "Greater": { var n = Two(); return n[0] > n[1]; }
            case "GreaterOrEqual": { var n = Two(); return n[0] >= n[1]; }
            case "Lower": { var n = Two(); return n[0] < n[1]; }
            case "LowerOrEqual": { var n = Two(); return n[0] <= n[1]; }
            default: return true;
        }
    }

    // ---- parameters ------------------------------------------------------------------------------

    private void Given(XElement at, Env env)
    {
        var kind = (string?)at.Attribute("Type");
        var over = kind is not null ? kind.Equals("Override", StringComparison.OrdinalIgnoreCase) : at.Name.LocalName == "OverrideTemplateParameters";
        foreach (var (name, value) in List(at, env, 0, over)) if (over || !env.ContainsKey(name)) env[name] = value;
    }

    private IEnumerable<(string Name, string Value)> List(XElement at, Env env, int deep, bool over = true)
    {
        if (deep > 40) yield break;
        foreach (var p in Children(at, env))
            switch (p.Name.LocalName)
            {
                case "UseParametersFn":
                    if (_functions.TryGetValue(Fill((string?)p.Attribute("Name") ?? "", env).Trim(), out var body))
                    {
                        var inside = env.With(List(p, env, deep + 1));
                        foreach (var x in Children(body, inside))
                            if (x.Name.LocalName is "Parameters" or "DefaultTemplateParameters" or "OverrideTemplateParameters") Given(x, inside);
                            else if (x.Name.LocalName == "ReturnParameters") foreach (var r in List(x, inside, deep + 1).ToList()) yield return r;
                    }
                    break;
                case "Parameters": foreach (var r in List(p, env, deep + 1)) yield return r; break;
                default:
                {
                    if (p.HasElements) break;
                    var name = Fill(p.Name.LocalName.Replace(Hash, '#'), env);
                    if (!over && env.ContainsKey(name)) break;
                    var value = Fill(p.Value, env);
                    switch (((string?)p.Attribute("Process"))?.ToLowerInvariant())
                    {
                        case "param": if (!env.TryGetValue(value, out var there)) continue; value = there; break;
                        case "int": if (Sum(value) is { } i) value = N(Math.Truncate(i)); break;
                        case "float": if (Sum(value) is { } f) value = N(f); break;
                    }
                    yield return (name, value);
                    break;
                }
            }
    }
    private static string N(double v) => v.ToString(CultureInfo.InvariantCulture);
    private static double? Sum(string code) => double.TryParse(code, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v
        : code.Length == 0 || code.Contains('#') ? null : new CockpitCode(code).Result();

    private static string Fill(string text, Env env)
    {
        for (var i = 0; i < 12 && text.Contains('#'); i++)
        {
            var next = Hole.Replace(text, m => env.TryGetValue(m.Groups[1].Value, out var v) && !v.Contains(m.Value) ? v : m.Value);
            if (next == text || next.Length > 200_000) break;
            text = next;
        }
        return text.Trim();
    }

    private string Code(string text, Env env)
    {
        text = Fill(text, env);
        for (var i = 0; i < 5 && text.Contains('@'); i++)
        {
            var next = Fill(MacroName.Replace(text, m => _macros.TryGetValue(m.Groups[1].Value, out var v) ? v : m.Value), env);
            if (next == text || next.Length > 200_000) break;
            text = next;
        }
        return text;
    }

    // ---- a template that isn't here: known by what it is given --------------------------------------

    private static void Use(Part part, IReadOnlyList<(string Name, string Value)> given)
    {
        string? own = null, type = null;
        foreach (var (name, value) in given)
        {
            if (value.Length == 0) continue;
            if (name is "SWITCH_POSITION_VAR") own = value;
            if (name is "SWITCH_POSITION_TYPE") type = value;
            if (name is "TOOLTIPID" or "TOOLTIP_TITLE" or "TOOLTIPTEXT" or "DESCR" or "TOOLTIP") Named(part, value);
            if (name.Equals("MOUSEFLAGS", StringComparison.OrdinalIgnoreCase)) part.Mouse += "+" + value;
            if (Shown.IsMatch(name)) Show(part, value);
            else if (value.Contains("(>") && !NoClick.IsMatch(name)) part.Clicks.Add(value);
        }
        if (own is not null && !own.Contains('#') && !own.Contains('(') && type is null or "L") { part.Shows.Add("L:" + own); part.Sets.Add("L:" + own); }
    }

    private static void Named(Part part, string tip) { if (part.Tip.Length == 0 && !tip.Contains('(') && !tip.Contains('#')) part.Tip = tip; }

    private static void Show(Part part, string code)
    {
        foreach (Match m in Reads.Matches(code))
        {
            var name = m.Groups[1].Value.Trim();
            if (name.Contains('#')) continue;
            part.Shows.Add(name);
            if (m.Groups[2].Value.Trim(' ', ',') is { Length: > 0 } unit) part.Units.TryAdd(name, unit);
        }
    }

    // ---- the text ------------------------------------------------------------------------------------

    private const char Hash = 'ǂ';
    /// <summary>The simulator takes what an XML reader doesn't: "&lt;MouseFlags>..&lt;/MOUSEFLAGS>", a bare "&amp;", "--" in a comment, a parameter in a tag's name.</summary>
    internal static string Mend(string text) => Ends.Replace(Tags.Replace(LooseAnd.Replace(Comment.Replace(text, ""), "&amp;"),
        m => m.Groups[1].Value + m.Groups[2].Value.Replace('#', Hash)), "<$1$2>$3</$1>");

    private const RegexOptions O = RegexOptions.Compiled, OI = RegexOptions.Compiled | RegexOptions.IgnoreCase;
    private static readonly Regex
        Hole = new(@"#(\w+)#", O), MacroName = new(@"@(\w+)", O),
        Comment = new("<!--.*?-->", O | RegexOptions.Singleline),
        LooseAnd = new(@"&(?!(?:[a-zA-Z]+|#\d+|#x[0-9a-fA-F]+);)", O),
        Tags = new(@"(</?)([\w#]*#[\w#]*)", O),
        Ends = new(@"<([\wǂ]+)(\s[^<>]*[^<>/]|)>([^<]*)</[\wǂ]+\s*>", O),
        Reads = new(@"\(\s*((?:L|A|B):[^,()>#]+)(,[^()]*)?\)", OI),
        Shown = new(@"^(ANIM_CODE|ANIM_LVAR|POSITION_CODE|VALUE|STATE\d_TEST)$", OI),
        NoClick = new("ANIM|EMISSIVE|UPDATE|VISIB|TOOLTIP|SOUND", OI),
        Hand = new("Switch|Knob|Button|Lever|Push|Handle|Interact|MouseRect|Yoke|Wheel|Breaker", OI),
        NoHand = new("EMISSIVE|ANIM|VISIB|SOUND|SEQUENCE|GEAR_|WheelFlare", OI);
}

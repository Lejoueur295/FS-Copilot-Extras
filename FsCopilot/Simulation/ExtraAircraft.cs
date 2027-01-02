// What one aircraft needs beyond its profile, from a file in Extras\ (one file per aircraft). The same source is
// compiled into FsCopilot.exe and FsCopilotExtras.exe, so both read a file the same way.
#nullable enable
namespace FsCopilot.Simulation;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

// How the priority button (an Airbus sidestick's red one) shows in its variable.
public enum RedSignal
{
    // The value changes at every press (A350).
    Change,
    // The value goes to 1 for a moment at every press (A380).
    Press,
    // The value is 1 for as long as the button is held.
    Held
}

// Both pilots' controls together. A null name is something this aircraft doesn't have.
public sealed class ExtraSticks
{
    public static readonly string[] Axes = ["pitch", "roll", "rudder", "tiller", "left_brake", "right_brake"];
    // The simulator's event of each axis, which the pilot's hardware sends and the aircraft listens to.
    public string[] Events { get; } = ["AXIS_ELEVATOR_SET", "AXIS_AILERONS_SET", "AXIS_RUDDER_SET", "AXIS_STEERING_SET", "AXIS_LEFT_BRAKE_SET", "AXIS_RIGHT_BRAKE_SET"];
    public bool[] Shared { get; } = [true, true, true, true, true, true];
    // 0 captain, 1 first officer: the seat picked in the aircraft's tablet.
    public string? Seat { get; internal set; }
    public string? RedCaptain { get; internal set; }
    public string? RedFirstOfficer { get; internal set; }
    // One variable for both red buttons.
    public string? RedBoth { get; internal set; }
    public RedSignal Red { get; internal set; } = RedSignal.Change;
    // Captain's, first officer's: put back to 0 at once, still held or not. For a button that makes the aircraft
    // itself shut out the stick both pilots' hands go through.
    public bool[] RedLetGo { get; } = new bool[2];
    // Priority lasts for as long as the button is held, and stays once it was held this many seconds. 0: held for
    // a second gives it, again takes it back.
    public double LocksAfter { get; internal set; }
    public bool WhileHeld => LocksAfter > 0;
    // One press gives priority for good, again gives it back, the other pilot's takes it over (the A220's
    // glareshield buttons).
    public bool PressOnce { get; internal set; }
    // Lit lights are written over and over, for an aircraft that puts them out every frame.
    public bool LightsKept { get; internal set; }
    // Captain's red arrow and green light, first officer's red arrow and green light.
    public string?[] Lights { get; } = new string?[4];
    // The sticks as drawn: captain's roll and pitch, first officer's roll and pitch.
    public string?[] Drawn { get; } = new string?[4];
    public bool DrawnReversed { get; internal set; }
    // "dual input", "priority left", "priority right". Off for an aircraft that says them itself.
    public bool Callouts { get; internal set; }
    // The aircraft's own dual input, priority left and priority right calls: said while the variable is 1. Null: a
    // recording.
    public string?[] Calls { get; } = new string?[3];
    // What the variable has to be for that call: 1, or the call's number in an aircraft with one variable for all
    // of them.
    public double[] CallValues { get; } = [1, 1, 1];
    // Calls this aircraft doesn't have: never said, not as a recording either.
    public bool[] CallOff { get; } = new bool[3];

    // Yokes joined under the floor (Boeing, most others): both pilots holding the same turn is that turn, not
    // twice as much. Off, as in an Airbus, the two sticks add up.
    public bool Linked => Joined.Any(x => x);
    // The same for each control: pedals are joined in most aircraft, sidesticks aren't.
    public bool[] Joined { get; } = new bool[6];

    // What the aircraft gets from both pilots, before it's limited to full travel.
    public double Together(int axis, double captain, double firstOfficer) =>
        axis >= 4 ? Math.Max(captain, firstOfficer)     // brakes: the harder of the two
        : Joined[axis] && captain * firstOfficer > 0 ? Math.Abs(captain) >= Math.Abs(firstOfficer) ? captain : firstOfficer
        : captain + firstOfficer;

    public bool HasPriority => RedBoth is not null || RedCaptain is not null || RedFirstOfficer is not null;
}

// Typing on the real keyboard, and keys clicked in the cockpit.
public sealed class ExtraTyping
{
    // The variable of a key, with {side} and {key} in it. Empty when a key is pressed with Press.
    public string Key { get; internal set; } = "";
    // For keys that are no L: variable: the command that presses one, with {key} and mostly {side} in it. FS
    // Copilot runs it.
    public string? Press { get; internal set; }
    // 1 while that side takes what is typed. Without {side} in it, that is this pilot's own side.
    public string Field { get; internal set; } = "";
    public bool FieldHasSide => Field.Contains("{side}");
    // What {side} stands for: the captain's, the first officer's.
    public string[] Sides { get; internal set; } = ["1", "2"];
    // Keys this aircraft calls something else.
    public Dictionary<string, string> Names { get; } = new(StringComparer.OrdinalIgnoreCase);
    // In order with the clicks on the displays (A350 only: its display pages carry the keys).
    public bool WithClicks { get; internal set; }

    private string Fill(string text, int side, string key) =>
        text.Replace("{side}", Sides[side - 1]).Replace("{key}", Names.GetValueOrDefault(key, key));
    public string Variable(int side, string key) => Fill(Key, side, key);
    public string? Command(int side, string key) => Press is null ? null : Fill(Press, side, key);
    public string FieldVariable(int side) => Field.Replace("{side}", Sides[side - 1]);
}

// The aircraft's displays: the other pilot's mouse on them, and the page they show.
public sealed class ExtraScreens
{
    // Displays that show where the other pilot's mouse is.
    public IReadOnlyList<string> Mouse { get; internal set; } = [];
    public IReadOnlyList<ExtraPage> Pages { get; internal set; } = [];
    // Parts of a page (element ids) each pilot keeps to themselves: clicks and typing there aren't shared.
    public IReadOnlyList<string> Private { get; internal set; } = [];
    // Variables a tablet orders something with and the aircraft clears again in the same frame: taken from the page.
    public IReadOnlyList<string> Orders { get; internal set; } = [];
    // Text fields that hold the pilot in control's text on both PCs during a session, then the own one again.
    public IReadOnlyList<ExtraField> Fields { get; internal set; } = [];
    // The display that takes the real keyboard, the event it passes the typed line on with, and the cockpit's
    // ENTER key.
    public ExtraTyped? Typed { get; internal set; }
    // The name the typed line travels under, next to the fields' own names.
    public const string Keyboard = "keyboard";
    public bool Shares(string field) => field == Keyboard ? Typed is { Fields.Count: 0 } : Fields.Any(x => x.Field == field);
    // Groups of buttons of which one is lit: the same one on both PCs.
    public IReadOnlyList<ExtraTabs> Tabs { get; internal set; } = [];
    // Settings, values and flight plans of displays made with the simulator's own avionics framework.
    public ExtraAvionics? Avionics { get; internal set; }
    // Displays drawn by the aircraft's own program (WASM): their clicks, drags and the other pilot's mouse.
    public IReadOnlyList<ExtraWasm> Wasm { get; internal set; } = [];
    // Is this one of them? (DU#2)
    public bool Draws(string key) => ExtraWasm.Has(Wasm, key);
    // Is this display compared with the other pilot's?
    public bool Compares(string key) => key.Split('|')[0] is var name && (Avionics?.Screen == name || Tabs.Any(t => t.Screen == name));
    // Does this display (its name, or its name|settings) share a page?
    public bool Has(string key) => Pages.Any(p => p.Screen == key.Split('|')[0]);
}

/// <summary>
/// One value a display keeps in its own store (Redux), such as the page it shows. The display page writes it to
/// <see cref="Variable"/>, and puts the other pilot's there with one of the store's own actions.
/// </summary>
/// <param name="Read">Where it stands in the store: dus.2.1.mfw</param>
/// <param name="How">set (the action takes the value), toggle, or up / down (one step at a time)</param>
/// <param name="With">What goes with the action, as JSON. "value" in it is the value.</param>
/// <param name="None">For an option in the simulator's storage (stored:): what counts while the pilot never set it.</param>
/// <param name="Prefix">What its name starts with there, and not in the event.</param>
public sealed record ExtraField(string Screen, string Field, string? Event = null, string? None = null, string? Prefix = null);

/// <summary>Buttons of a display of which one is lit.</summary>
/// <param name="Buttons">Which ones, as a CSS selector. Those next to each other are a group.</param>
/// <param name="On">The class the lit one has.</param>
/// <param name="Router">Instead of buttons: where the display's element keeps its pages (an FMC of the avionics framework).</param>
public sealed record ExtraTabs(string Screen, string Buttons, string On, string? Router = null);

/// <summary>
/// What displays made with the simulator's avionics framework (Garmin and Honeywell displays of many aircraft)
/// tell each other. One display per PC compares it with the other pilot's, the pilot who touched a display last counts.
/// </summary>
/// <param name="Settings">Names of settings: mapRange_3</param>
/// <param name="Own">Those of them the aircraft saves for its pilot: each has their own again after the session.</param>
/// <param name="Plans">Numbers of the flight plans: 0 is mostly the active one.</param>
/// <param name="EditedPlan">The plan that is being changed, compared only while <paramref name="EditedWhile"/> is 1.</param>
/// <param name="PlansName">For avionics that give their flight planner a name of its own.</param>
public sealed record ExtraAvionics(string Screen, IReadOnlyList<string> Settings, IReadOnlyList<string> Own,
    IReadOnlyList<ExtraValue> Values, IReadOnlyList<int> Plans, int EditedPlan, string? EditedWhile, string PlansName);

/// <summary>A value the displays pass on to each other, such as a typed speed.</summary>
/// <param name="By">Parts of the message that say which one it is: [type, label]</param>
/// <param name="Value">The part that is the value. Null: all of it.</param>
public sealed record ExtraValue(string Event, IReadOnlyList<string> By, string? Value, IReadOnlyList<string> Ignore);

/// <summary>
/// The line typed for the whole cockpit. Shared as it is typed on <paramref name="Screen"/>; or, with
/// <paramref name="Fields"/>, one line per pilot that goes along with the click on a field of those displays.
/// </summary>
public sealed record ExtraTyped(string Screen, string Text, IReadOnlyList<string> Enter, IReadOnlyList<string> Fields);

public sealed record ExtraPage(string Screen, string Read, string? Set, string? Toggle, string? Up, string? Down, string With)
{
    public const string Prefix = "L:FSC_PAGE_";
    // Goes up whenever a value from the other pilot waits: the display looks at one variable instead of all.
    public const string Count = Prefix + "COUNT";
    public string Variable => Prefix + System.Text.RegularExpressions.Regex.Replace(Read, "[^A-Za-z0-9]+", "_").ToUpperInvariant();
    // One more than the value, so 0 means nothing. A value the other display doesn't have (-1) is left out.
    public string Command => "Number(value) < 0 ? '' : `${Number(value) + 1} (>" + Variable + "_TO) (" + Count + ") 1 + (>" + Count + ")`";
}

// A group of controls each pilot can choose to share or not, with a tick box in the aircraft's tab.
public sealed record ExtraSwitch(string Name, string About, IReadOnlyList<string> Variables, bool On)
{
    public bool Has(string variable) => ExtraAircraft.Listed(Variables, variable);
}

/// <summary>
/// An aircraft option that is the pilot in control's on both PCs during a session, each PC then puts its own back.
/// </summary>
/// <param name="Except">Values that are never copied to the other PC.</param>
/// <param name="Event">The event that changes it, for one the aircraft doesn't notice when it is only written: K:NAME</param>
public sealed record ExtraSetting(string Variable, IReadOnlyList<double> Except, string? Event = null)
{
    // How it's put in the aircraft, as a profile's set: would say it. Null: just written.
    public string? Command => Except.Count == 0 ? Event is null ? null : "`" + Written + "`"
        : string.Join(" || ", Except.Select(x => "value == " + x.ToString(System.Globalization.CultureInfo.InvariantCulture))) + " ? '' : `" + Written + "`";
    private string Written => "${value} (>" + (Event ?? Variable) + ")";
}

public sealed class ExtraAircraft
{
    public string Name { get; private set; } = "";
    // Parts of the aircraft's folder name.
    public IReadOnlyList<string> Folders { get; private set; } = [];
    public ExtraSticks? Sticks { get; private set; }
    public ExtraTyping? Typing { get; private set; }
    // Payload weights go from the host to the others, after boarding.
    public bool Weights { get; private set; }
    // 1 while the aircraft boards by itself.
    public string? Boarding { get; private set; }
    // The position comes from the PC of whoever hand-flies.
    public bool Position { get; private set; }
    public IReadOnlyList<ExtraSwitch> Switches { get; private set; } = [];
    // Thrust levers and the like: the pilot who moved one last has it, and the other PC is held there.
    public IReadOnlyList<string> Levers { get; private set; } = [];
    // From idle to full in their own unit. Null: 1, or 100 for percent.
    public double? LeverTravel { get; private set; }
    // What says that the autothrottle moves the levers: a variable, and its value then (null: anything but 0).
    public (string Variable, double? At)? LeversDriven { get; private set; }
    public ExtraScreens? Screens { get; private set; }
    // The pilot in control's during a session, then each pilot's own again.
    public IReadOnlyList<ExtraSetting> Settings { get; private set; } = [];
    // The tablet's boxes for the SimBrief ID, by their id in the page. FS Copilot has a box of its own that fills
    // them.
    public IReadOnlyList<string> Simbrief { get; private set; } = [];
    // The same for a tablet that is no web page: the variable that holds the ID. It's one of the Settings too.
    public string? SimbriefVariable { get; private set; }
    // The tablet asks for the SimBrief user name, the number would be refused.
    public bool SimbriefNames { get; private set; }
    public bool HasSimbrief => Simbrief.Count > 0 || SimbriefVariable is not null;
    public bool IsLever(string variable) => Listed(Levers, variable);
    // An aircraft with a program of its own beside the simulator: the "program:" part.
    public ExtraProgram? Program { get; private set; }

    // By name, or by a start ending in *.
    public static bool Listed(IEnumerable<string> list, string name) => list.Any(m =>
        m.EndsWith('*') ? name.StartsWith(m[..^1], StringComparison.OrdinalIgnoreCase) : name.Equals(m, StringComparison.OrdinalIgnoreCase));

    // The file it comes from.
    public string Source { get; private set; } = "";
    public IReadOnlyList<string> Problems { get; private set; } = [];

    private ExtraAircraft() { }

    // Values the helper shares through FS Copilot that no profile has to list: the priority, and the typed keys.
    // Linked only for an aircraft that has a file. (Sticks travel on their own, in FlightControlsLink.)
    public static readonly string[] SharedValues =
        ["L:A350K_PRIO", .. new[] { "CPT", "FO" }.SelectMany(side => Enumerable.Range(0, 4).Select(i => $"L:A350K_KEYS_{side}_{i}"))];

    // ---- which one is loaded ----

    public static string Folder => Path.Combine(AppContext.BaseDirectory, "Extras");
    private static readonly ExtraFiles Files = new(Folder);
    private static Timer? _watch;
    // What the files say now: a saved change counts within a second.
    public static IReadOnlyList<ExtraAircraft> All
    {
        get
        {
            if (Volatile.Read(ref _watch) is null)
                lock (Files)
                    if (_watch is null)
                    {
                        Refresh();
                        Volatile.Write(ref _watch, new Timer(_ => Refresh(), null, 1000, 1000));
                    }
            return Files.All;
        }
    }
    // A file was saved, added or taken away.
    public static event Action? Changed;
    // A line for the log.
    public static event Action<string>? Said;

    private static int _busy;
    private static void Refresh()
    {
        if (Interlocked.Exchange(ref _busy, 1) == 1) return;
        try
        {
            if (!Files.Refresh(line => Said?.Invoke(line))) return;
            Changed?.Invoke();
        }
        catch (Exception e) { Said?.Invoke("Extras: " + e.Message); }
        finally { Volatile.Write(ref _busy, 0); }
    }

    public static ExtraAircraft? For(string? aircraft) => Pick(All, aircraft);

    // By folder name. The longest match wins ("inibuilds-a380" before "a380"). The Fenix has its own part of the
    // app and is never one of these.
    public static ExtraAircraft? Pick(IEnumerable<ExtraAircraft> all, string? aircraft)
    {
        if (string.IsNullOrWhiteSpace(aircraft) || IsFenix(aircraft)) return null;
        return Longest(all.Where(a => a.Program is null), aircraft);
    }

    // The file of an aircraft with a program of its own (the Fenix), which has its own part of the app.
    public static ExtraAircraft? WithProgram(string kind) => All.FirstOrDefault(a => a.Program?.Kind == kind);

    private static ExtraAircraft? Longest(IEnumerable<ExtraAircraft> all, string aircraft)
    {
        return all
            .Select(a => (a, length: a.Folders.Where(f => aircraft.Contains(f, StringComparison.OrdinalIgnoreCase)).Select(f => f.Length).DefaultIfEmpty(0).Max()))
            .Where(x => x.length > 0)
            .OrderByDescending(x => x.length)
            .Select(x => x.a).FirstOrDefault();
    }

    private static bool IsFenix(string name) =>
        name.Contains("FNX_", StringComparison.OrdinalIgnoreCase) || name.Contains("Fenix", StringComparison.OrdinalIgnoreCase);

    // ---- reading ----

    // Never throws. What can't be understood is left out and listed in Problems.
    public static ExtraAircraft Parse(string yaml, string source)
    {
        var a = new ExtraAircraft { Source = source };
        var r = new Reader();
        a.Problems = r.Problems;
        try
        {
            var stream = new YamlStream();
            stream.Load(new StringReader(yaml));
            if (stream.Documents.Count == 0 || stream.Documents[0].RootNode is not YamlMappingNode root)
            {
                r.Problems.Add("nothing in it yet: 'name:' and 'aircraft:' are needed");
                return a;
            }
            a.Read(r, root);
        }
        catch (YamlException e)
        {
            r.Problems.Add($"line {e.Start.Line}: this line can't be read. Look at the spaces at its start, and at the ':' ({e.Message})");
            a.Folders = [];
        }
        return a;
    }

    private void Read(Reader r, YamlMappingNode root)
    {
        r.Words(root, "", "name", "aircraft", "controls", "typing", "switches", "levers", "lever_travel", "levers_driven", "screens", "session", "weights", "boarding", "position", "program");
        Folders = r.List(root, "aircraft").Where(f => r.Long(f, root)).ToArray();
        Name = r.Text(root, "name") ?? Folders.FirstOrDefault() ?? "";
        if (Folders.Count == 0) r.Problems.Add("'aircraft:' is missing: a part of the aircraft's folder name");
        if (r.Part(root, "program") is { } own) Program = ReadProgram(r, own);
        Weights = r.Flag(root, "weights", false);
        Boarding = r.Variable(root, "boarding");
        Position = r.Flag(root, "position", false);
        if (r.Part(root, "controls") is { } s) Sticks = ReadSticks(r, s);
        if (r.Part(root, "typing") is { } t) Typing = ReadTyping(r, t);
        if (Position && Sticks is null) { r.Say(root, "position", "'position:' needs 'controls:': it follows the pilot who moves them"); Position = false; }
        if (r.Part(root, "screens") is { } d) Screens = ReadScreens(r, d);
        if (r.Part(root, "session") is { } o) ReadSession(r, o);
        Levers = r.List(root, "levers").Where(x => r.Shared(root, "levers", x)).ToArray();
        if (r.Text(root, "lever_travel") is not null) LeverTravel = r.Number(root, "lever_travel", 1, 0.01, 100000);
        if (r.Text(root, "levers_driven") is { } driven)
        {
            var m = Regex.Match(driven, @"^([LA]:[^=,]*[^=,\s])\s*(?:=\s*(-?\d+(?:\.\d+)?))?$", RegexOptions.IgnoreCase);
            if (m.Success) LeversDriven = (m.Groups[1].Value, m.Groups[2].Success ? double.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture) : null);
            else r.Say(root, "levers_driven", $"'{driven}' is not a variable (L:NAME), or one with its value (L:NAME = 3)");
        }
        Switches = r.Each(root, "switches").Select(n =>
        {
            r.Words(n, "switches", "name", "about", "variables", "on");
            return new ExtraSwitch(r.Text(n, "name") ?? "", r.Text(n, "about") ?? "", r.List(n, "variables").Where(x => r.Shared(n, "variables", x)).ToArray(), r.Flag(n, "on", false));
        }).Where(x =>
        {
            if (x.Name.Length > 0 && x.Variables.Count > 0) return true;
            r.Say(root, "switches", "each switch needs 'name:' and 'variables:'");
            return false;
        }).ToArray();
    }

    private void ReadSession(Reader r, YamlMappingNode n)
    {
        r.Words(n, "session", "simbrief", "settings", "page_values");
        var settings = new List<ExtraSetting>();
        var fields = new List<ExtraField>();
        // An ID kept in a variable, or the box of a web page.
        if (r.Items(n, "simbrief").FirstOrDefault() is YamlMappingNode id && r.Has(id, "variable"))
        {
            r.Words(id, "simbrief", "variable", "set");
            SimbriefVariable = r.Variable(id, "variable", written: true);
            if (SimbriefVariable is not null) settings.Add(new ExtraSetting(SimbriefVariable, [], r.Event(id, "set")));
        }
        else fields = ReadFields(r, n, "simbrief");
        Simbrief = fields.Select(f => f.Field).Distinct().ToArray();
        SimbriefNames = r.Items(n, "simbrief").OfType<YamlMappingNode>().Any(x => r.Text(x, "takes") == "name");
        foreach (var p in r.Each(n, "page_values", "screens"))
        {
            r.Words(p, "page_values", "screens", "values", "event", "stored", "prefix");
            if (r.Has(p, "stored")) { fields.AddRange(ReadStored(r, p)); continue; }
            string[] on = r.List(p, "screens").ToArray(), values = r.List(p, "values").ToArray();
            if (on.Length == 0 || values.Length == 0) { r.Say(p, "values", "it needs 'screens:' and 'values:'"); continue; }
            foreach (var bad in values.Where(v => !PagePath.IsMatch(v))) r.Say(p, "values", $"'{bad}' is not a place in the page's script, like Settings.weight_unit");
            fields.AddRange(values.Where(v => PagePath.IsMatch(v)).SelectMany(v => on.Select(x => new ExtraField(x, v, r.Text(p, "event")))));
        }
        if (fields.Count > 0) (Screens ??= new ExtraScreens()).Fields = [.. Screens.Fields, .. fields];
        foreach (var item in r.Items(n, "settings"))
        {
            var part = item as YamlMappingNode ?? new YamlMappingNode(new YamlScalarNode("variable"), item);
            r.Words(part, "settings", "variable", "except", "set");
            if (r.Variable(part, "variable", written: true) is not { } name)
            {
                if (r.Text(part, "variable") is null) r.Say(part, "variable", "each setting is a variable, or has 'variable:' and 'except:'");
                continue;
            }
            var except = new List<double>();
            foreach (var x in r.List(part, "except"))
                if (double.TryParse(x, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v)) except.Add(v);
                else r.Say(part, "except", $"'{x}' is not a number");
            if (settings.Any(s => s.Variable.Equals(name, StringComparison.OrdinalIgnoreCase))) r.Say(part, "variable", $"'{name}' is there twice");
            else settings.Add(new ExtraSetting(name, except, r.Event(part, "set")));
        }
        Settings = settings;
    }

    // A place in a page's script: Settings.weight_unit
    private static readonly System.Text.RegularExpressions.Regex PagePath = new(@"^[A-Za-z_$][\w$]*(\.[A-Za-z_$][\w$]*)+\z");

    // Options in the simulator's own storage: their names there, each with what counts while it was never set.
    private static IEnumerable<ExtraField> ReadStored(Reader r, YamlMappingNode p)
    {
        string? prefix = r.Text(p, "prefix"), say = r.Text(p, "event");
        var on = r.List(p, "screens");
        if (on.Length == 0 || r.Part(p, "stored") is not { } all) { r.Say(p, "stored", "it needs 'screens:', and under 'stored:' a line for each: NAME: what it is when never set"); yield break; }
        foreach (var (key, value) in all.Children)
        {
            var name = (key as YamlScalarNode)?.Value ?? "";
            if (!Stored.IsMatch(prefix + name) || value is not YamlScalarNode { Value: { Length: > 0 and <= 200 } none }) { r.Say(all, name, $"'{name}' needs a name of letters, digits and _, and what it is when never set"); continue; }
            foreach (var x in on) yield return new ExtraField(x, "stored:" + prefix + name, say, none, prefix);
        }
    }

    private static readonly System.Text.RegularExpressions.Regex Stored = new(@"^\w{1,80}\z");

    // Text fields of a tablet: one, or a list of them.
    private static List<ExtraField> ReadFields(Reader r, YamlMappingNode n, string key)
    {
        var fields = new List<ExtraField>();
        foreach (var f in r.Each(n, key, "field"))
        {
            r.Words(f, key, "screens", "field", "label", "takes", "stored", "prefix", "event");
            if (r.Text(f, "takes") is { } takes && takes is not ("name" or "id")) r.Say(f, "takes", "'takes:' is name or id");
            var on = r.List(f, "screens");
            if (r.Text(f, "stored") is { } stored)
            {
                var prefix = r.Text(f, "prefix");
                if (on.Length == 0 || !Stored.IsMatch(prefix + stored)) r.Say(f, "stored", "it needs 'screens:' and a name of letters, digits and _");
                else fields.AddRange(on.Select(x => new ExtraField(x, "stored:" + prefix + stored, r.Text(f, "event"), null, prefix)));
                continue;
            }
            // A box without an id is known by the words beside it.
            string? field = r.Text(f, "field"), label = r.Text(f, "label");
            if (field is null == label is null || on.Length == 0) { r.Say(f, "field", "each one needs 'screens:' and either 'field:' or 'label:'"); continue; }
            field ??= "label:" + label!.Trim();
            fields.AddRange(on.Select(x => new ExtraField(x, field)));
        }
        return fields;
    }

    private static string[] ReadOrders(Reader r, YamlMappingNode n)
    {
        var all = r.List(n, "orders");
        foreach (var bad in all.Where(x => !x.StartsWith("L:", StringComparison.Ordinal))) r.Say(n, "orders", $"'{bad}' has to be an L: variable");
        return all.Where(x => x.StartsWith("L:", StringComparison.Ordinal)).ToArray();
    }

    private static ExtraScreens ReadScreens(Reader r, YamlMappingNode n)
    {
        r.Words(n, "screens", "mouse", "pages", "private", "orders", "session_fields", "keyboard", "tabs", "avionics", "wasm");
        var fields = ReadFields(r, n, "session_fields");   // files made before "session: simbrief:"
        ExtraTyped? typed = null;
        if (r.Part(n, "keyboard") is { } k)
        {
            r.Words(k, "keyboard", "screen", "text", "enter", "fields");
            string? screen = r.Has(k, "screen") ? r.Text(k, "screen") : null, line = r.Text(k, "text");
            string[] enter = r.List(k, "enter").ToArray(), on = r.List(k, "fields").ToArray();
            if (screen is null == (on.Length == 0) || line is null || enter.FirstOrDefault()?.StartsWith("H:") != true)
                r.Say(k, "keyboard", "it needs 'text:', 'enter:' (an H: event first) and either 'screen:' (one line for both pilots) or 'fields:' (a line each)");
            else typed = new ExtraTyped(screen ?? "", line, enter, on);
        }
        var pages = new List<ExtraPage>();
        foreach (var p in r.Each(n, "pages", "screen"))
        {
            r.Words(p, "pages", "screen", "each", "value", "set", "toggle", "up", "down", "with");
            string? screen = r.Text(p, "screen"), value = r.Text(p, "value"), set = r.Text(p, "set"), toggle = r.Text(p, "toggle"), up = r.Text(p, "up"), down = r.Text(p, "down");
            if (screen is null || value is null) { r.Say(p, "screen", "each one needs 'screen:' and 'value:'"); continue; }
            if ((set is null ? 0 : 1) + (toggle is null ? 0 : 1) + (up is null && down is null ? 0 : 1) != 1 || up is null != down is null)
            { r.Say(p, "value", "each one needs 'set:', or 'toggle:', or both 'up:' and 'down:'"); continue; }
            var each = new List<Dictionary<string, string>> { new() };
            if (r.Has(p, "each") && r.Part(p, "each") is { } e)
                foreach (var name in e.Children.Keys.OfType<YamlScalarNode>().Select(k => k.Value ?? ""))
                    each = each.SelectMany(so => r.List(e, name).Select(x => new Dictionary<string, string>(so) { [name] = x })).ToList();
            foreach (var one in each)
            {
                string Fill(string text) => one.Aggregate(text, (t, x) => t.Replace("{" + x.Key + "}", x.Value));
                if (Json(Fill(r.Text(p, "with") ?? "value")) is not { } with) { r.Say(p, "with", "'with:' can't be read. It looks like \"{index: 1, page: value}\""); break; }
                pages.Add(new ExtraPage(screen, Fill(value), set, toggle, up, down, with));
            }
        }
        foreach (var twice in pages.GroupBy(x => x.Variable).Where(g => g.Count() > 1)) r.Say(n, "pages", $"'{twice.First().Read}' is there twice");
        return new ExtraScreens
        {
            Mouse = r.List(n, "mouse"), Pages = pages.DistinctBy(x => x.Variable).ToArray(),
            Private = r.List(n, "private"), Orders = ReadOrders(r, n), Fields = fields, Typed = typed, Tabs = ReadTabs(r, n), Avionics = ReadAvionics(r, n),
            Wasm = ReadWasm(r, n)
        };

        // {index: 2, page: value}: written as in the file, sent as JSON.
        static string? Json(string text)
        {
            try
            {
                var stream = new YamlStream();
                stream.Load(new StringReader(text));
                return stream.Documents.Count == 0 ? null : Node(stream.Documents[0].RootNode);
            }
            catch (YamlException) { return null; }
        }
        static string Node(YamlNode node) => node switch
        {
            YamlMappingNode m => "{" + string.Join(",", m.Children.Select(c => $"{Quoted(((YamlScalarNode)c.Key).Value ?? "")}:{Node(c.Value)}")) + "}",
            YamlSequenceNode q => "[" + string.Join(",", q.Children.Select(Node)) + "]",
            YamlScalarNode { Value: { } v } => Regex.IsMatch(v, @"^(-?\d+(\.\d+)?|true|false|null)$") ? v : Quoted(v),
            _ => "null"
        };
        static string Quoted(string s) => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
    }

    private static List<ExtraTabs> ReadTabs(Reader r, YamlMappingNode n)
    {
        var tabs = new List<ExtraTabs>();
        foreach (var t in r.Each(n, "tabs", "screen"))
        {
            r.Words(t, "tabs", "screen", "buttons", "lit", "router", "while");
            string? screen = r.Text(t, "screen"), buttons = r.Text(t, "buttons"), lit = r.Text(t, "lit");
            if (screen is not null && buttons is null && lit is null && r.Text(t, "router") is { } router) { tabs.Add(new ExtraTabs(screen, "", r.Text(t, "while") ?? "", router)); continue; }
            if (screen is null || buttons is null || lit is null) { r.Say(t, "screen", "each one needs 'screen:', 'buttons:' and 'lit:' (or 'screen:' and 'router:')"); continue; }
            tabs.Add(new ExtraTabs(screen, buttons, lit.TrimStart('.')));
        }
        return tabs;
    }

    // yes (all of them), names ([DU, ISIS]), or a line each with "gauge:" and more.
    private static List<ExtraWasm> ReadWasm(Reader r, YamlMappingNode n)
    {
        var all = new List<ExtraWasm>();
        if (!r.Has(n, "wasm")) return all;
        var names = r.List(n, "wasm");
        if (names is [var word] && word.ToLowerInvariant() is "yes" or "true" or "on" or "all") return [new ExtraWasm(ExtraWasm.All, [])];
        if (names is [var off] && off.ToLowerInvariant() is "no" or "false" or "off") return all;
        if (names.Length > 0) return names.Select(x => new ExtraWasm(x, [])).ToList();
        foreach (var w in r.Each(n, "wasm", "gauge"))
        {
            r.Words(w, "wasm", "gauge", "numbers", "page", "hover", "clicks", "follow", "captain", "first_officer");
            if (r.Text(w, "gauge") is not { } gauge) { r.Say(w, "gauge", "each one needs 'gauge:', the name after wasm_gauge= in the log"); continue; }
            var numbers = r.List(w, "numbers").Select(x => int.TryParse(x, out var i) ? i : 0).ToArray();
            if (numbers.Any(i => i < 1)) { r.Say(w, "numbers", "'numbers:' are whole numbers from 1: [1, 2]"); continue; }
            var page = r.Text(w, "page");
            if (page is not null && !page.StartsWith("L:", StringComparison.OrdinalIgnoreCase)) { r.Say(w, "page", "'page:' is a variable: L:NAME"); page = null; }
            string? Light(string key)
            {
                var name = r.Text(w, key);
                if (name is null || name.StartsWith("L:", StringComparison.OrdinalIgnoreCase)) return name;
                r.Say(w, key, $"'{key}:' is the variable of a light: L:NAME");
                return null;
            }
            bool Yes(string key) => r.Text(w, key)?.ToLowerInvariant() is not ("no" or "false" or "off");
            all.Add(new ExtraWasm(gauge, numbers, page, Yes("hover"), Yes("clicks"),
                r.Text(w, "follow")?.ToLowerInvariant() is "yes" or "true" or "on", Light("captain"), Light("first_officer")));
        }
        return all;
    }

    private static ExtraAvionics? ReadAvionics(Reader r, YamlMappingNode n)
    {
        if (r.Part(n, "avionics") is not { } a) return null;
        r.Words(a, "avionics", "screen", "settings", "own_settings", "values", "flight_plans", "edited_plan", "plans_name");
        if (r.Text(a, "screen") is not { } screen) { r.Say(a, "avionics", "it needs 'screen:', one display that is always on"); return null; }
        string[] own = r.List(a, "own_settings"), settings = r.List(a, "settings");
        foreach (var x in own.Intersect(settings)) r.Say(a, "own_settings", $"'{x}' is in 'settings:' too: one of them is enough");
        var values = new List<ExtraValue>();
        foreach (var v in r.Each(a, "values", "event"))
        {
            r.Words(v, "values", "event", "by", "value", "ignore");
            if (r.Text(v, "event") is { } name) values.Add(new ExtraValue(name, r.List(v, "by"), r.Text(v, "value"), r.List(v, "ignore")));
            else r.Say(v, "event", "each one needs 'event:'");
        }
        var plans = new List<int>();
        foreach (var x in r.List(a, "flight_plans"))
            if (int.TryParse(x, out var number) && number is >= 0 and < 100) plans.Add(number);
            else r.Say(a, "flight_plans", $"'{x}' is not the number of a flight plan");
        var edited = -1;
        string? during = null;
        if (r.Part(a, "edited_plan") is { } e)
        {
            r.Words(e, "edited_plan", "plan", "while");
            edited = (int)r.Number(e, "plan", 1, 0, 99);
            during = r.Variable(e, "while");
            if (during is null || plans.Count == 0) { r.Say(e, "while", "it needs 'while:', the variable that is 1 during it, and 'flight_plans:' next to it"); during = null; }
        }
        if (settings.Length + own.Length + values.Count + plans.Count == 0) { r.Say(a, "avionics", "it needs 'settings:', 'own_settings:', 'values:' or 'flight_plans:'"); return null; }
        return new ExtraAvionics(screen, [.. settings.Union(own)], own, values, plans, edited, during, r.Text(a, "plans_name") ?? "");
    }

    private static ExtraSticks ReadSticks(Reader r, YamlMappingNode n)
    {
        var s = new ExtraSticks();
        r.Words(n, "controls", "share", "linked", "seat", "priority_button", "priority_lights", "drawn_sticks", "callouts", "events");
        if (r.Has(n, "share"))
        {
            string[] groups = ["pitch", "roll", "rudder", "tiller", "brakes"];
            var share = r.List(n, "share");
            foreach (var x in share.Where(x => !groups.Contains(x, StringComparer.OrdinalIgnoreCase)))
                r.Say(n, "share", $"'{x}' is not one of {string.Join(", ", groups)}");
            for (var i = 0; i < s.Shared.Length; i++) s.Shared[i] = share.Contains(groups[Math.Min(i, 4)], StringComparer.OrdinalIgnoreCase);
        }
        s.Seat = r.Variable(n, "seat");
        string[] joinable = ["pitch", "roll", "rudder", "tiller"];
        var linked = r.Has(n, "linked") ? r.List(n, "linked") : [];
        if (linked.Any(x => joinable.Contains(x, StringComparer.OrdinalIgnoreCase)))
        {
            foreach (var x in linked.Where(x => !joinable.Contains(x, StringComparer.OrdinalIgnoreCase)))
                r.Say(n, "linked", $"'{x}' is not one of {string.Join(", ", joinable)}");
            for (var i = 0; i < 4; i++) s.Joined[i] = linked.Contains(joinable[i], StringComparer.OrdinalIgnoreCase);
        }
        else if (r.Flag(n, "linked", false)) Array.Fill(s.Joined, true, 0, 4);
        if (r.Part(n, "callouts") is { } calls)
        {
            s.Callouts = true;
            string[] names = ["dual_input", "priority_left", "priority_right"];
            r.Words(calls, "callouts", names);
            for (var i = 0; i < 3; i++)
            {
                if (r.Text(calls, names[i]) is not { } text) continue;
                if (text.ToLowerInvariant() is "no" or "false" or "off") { s.CallOff[i] = true; continue; }
                (s.Calls[i], s.CallValues[i]) = r.VariableAndValue(calls, names[i]);
            }
        }
        if (r.Part(n, "events") is { } e)
        {
            r.Words(e, "events", ExtraSticks.Axes);
            for (var i = 0; i < s.Events.Length; i++)
                if (r.Text(e, ExtraSticks.Axes[i]) is { } name)
                {
                    if (Regex.IsMatch(name, "^[A-Za-z0-9_.#]+$")) s.Events[i] = name;
                    else r.Say(e, ExtraSticks.Axes[i], $"'{name}' is not the name of an event (write it without K:)");
                }
        }
        if (r.Part(n, "priority_button") is { } b)
        {
            r.Words(b, "priority_button", "captain", "first_officer", "both", "signal", "let_go", "locks_after", "press_once");
            s.RedCaptain = r.Variable(b, "captain");
            s.RedFirstOfficer = r.Variable(b, "first_officer");
            s.RedBoth = r.Variable(b, "both");
            if (r.Text(b, "signal") is { } signal)
            {
                if (Enum.TryParse<RedSignal>(signal, true, out var kind) && Enum.IsDefined(kind) && !char.IsDigit(signal[0])) s.Red = kind;
                else r.Say(b, "signal", $"'{signal}' is not one of change, press, held");
            }
            if (r.Text(b, "let_go") is { } go)
            {
                (s.RedLetGo[0], s.RedLetGo[1]) = go.ToLowerInvariant() switch
                {
                    "captain" => (true, false), "first_officer" => (false, true), "both" or "yes" or "true" => (true, true), _ => (false, false)
                };
                if (!s.RedLetGo.Any(x => x)) r.Say(b, "let_go", $"'{go}' is not one of captain, first_officer, both");
            }
            if (r.Has(b, "locks_after"))
            {
                s.LocksAfter = r.Number(b, "locks_after", 40, 1, 3600);
                if (s.Red != RedSignal.Held || s.RedCaptain is null || s.RedFirstOfficer is null)
                {
                    r.Say(b, "locks_after", "needs 'signal: held', 'captain:' and 'first_officer:'");
                    s.LocksAfter = 0;
                }
            }
            s.PressOnce = r.Flag(b, "press_once", false);
            if (s.PressOnce && (s.Red == RedSignal.Held || s.RedCaptain is null || s.RedFirstOfficer is null))
            {
                r.Say(b, "press_once", "needs 'signal: press' or 'signal: change', 'captain:' and 'first_officer:'");
                s.PressOnce = false;
            }
            if (!s.WhileHeld && s.RedLetGo.Any(x => x)) { r.Say(b, "let_go", "needs 'locks_after:'"); Array.Clear(s.RedLetGo); }
            if (s.RedBoth is not null && s.Red == RedSignal.Held)
            {
                // The other pilot's hold, arriving through the profile, would look like this pilot's.
                r.Say(b, "both", "'signal: held' needs 'captain:' and 'first_officer:': with one variable for both nobody knows who holds it");
                s.RedBoth = null;
            }
            if (s.RedBoth is not null && (s.RedCaptain ?? s.RedFirstOfficer) is not null)
            {
                r.Say(b, "both", "use 'both:', or 'captain:' and 'first_officer:', not all of them");
                s.RedCaptain = s.RedFirstOfficer = null;
            }
        }
        if (r.Part(n, "priority_lights") is { } l)
        {
            Four(l, "priority_lights", s.Lights, "captain_red", "captain_green", "first_officer_red", "first_officer_green", "keep_on");
            s.LightsKept = r.Flag(l, "keep_on", false);
        }
        if (r.Part(n, "drawn_sticks") is { } d)
        {
            Four(d, "drawn_sticks", s.Drawn, "captain_roll", "captain_pitch", "first_officer_roll", "first_officer_pitch", "reversed");
            s.DrawnReversed = r.Flag(d, "reversed", false);
        }
        return s;

        void Four(YamlMappingNode from, string part, string?[] to, params string[] words)
        {
            r.Words(from, part, words);
            for (var i = 0; i < to.Length; i++) to[i] = r.Variable(from, words[i], written: true);
        }
    }

    private static ExtraProgram? ReadProgram(Reader r, YamlMappingNode n)
    {
        r.Words(n, "program", ["kind", "audio_panels", "mcdu", "tablet", "flight_data", "options", "simbrief", .. ExtraProgram.Parts.Keys]);
        var kind = (r.Text(n, "kind") ?? "").ToLowerInvariant();
        if (!ExtraProgram.Kinds.Contains(kind))
        {
            r.Say(n, "kind", $"'kind:' says which program it is. FsCopilotExtras knows: {string.Join(", ", ExtraProgram.Kinds)}");
            return null;
        }
        var p = new ExtraProgram { Kind = kind, AudioPanels = r.List(n, "audio_panels").Where(x => r.Shared(n, "audio_panels", x)).ToArray() };
        foreach (var (part, paths) in ExtraProgram.Parts)
        {
            if (r.Part(n, part) is not { } m) continue;
            r.Words(m, part, paths.Select(x => x.Split('.')[0]).Distinct().ToArray());
            var found = new Dictionary<string, string>();
            foreach (var group in paths.GroupBy(x => x.Split('.')[0]))
            {
                var words = group.Where(x => x.Contains('.')).Select(x => x.Split('.')[1]).ToArray();
                if (words.Length == 0) { if (r.Variable(m, group.Key, written: true) is { } one) found[$"{part}.{group.Key}"] = one[2..]; continue; }
                if (r.Part(m, group.Key) is not { } line) continue;
                r.Words(line, $"{part}: {group.Key}", words);
                foreach (var w in words) if (r.Variable(line, w, written: true) is { } v) found[$"{part}.{group.Key}.{w}"] = v[2..];
            }
            var missing = paths.Where(x => !found.ContainsKey($"{part}.{x}")).ToArray();
            if (missing.Length > 0) r.Say(n, part, $"'{part}:' is off, it needs all its names. Missing: {string.Join(", ", missing)}");
            else foreach (var (k, v) in found) p.Names[k] = v;
        }
        if (r.Part(n, "mcdu") is { } mcdu)
        {
            r.Words(mcdu, "mcdu", "key", "display", "keys", "page_keys");
            string key = r.Text(mcdu, "key") ?? "", display = r.Text(mcdu, "display") ?? "";
            if (!key.StartsWith("L:") || !key.Contains("{side}") || !key.Contains("{key}")) r.Say(mcdu, "key", "'key:' is the variable of a key, with {side} and {key} in it: L:S_CDU{side}_KEY_{key}");
            else if (!display.Contains("{side}")) r.Say(mcdu, "display", "'display:' is the name of the screen's text, with {side} in it");
            else
            {
                p.McduKey = key; p.McduDisplay = display;
                p.McduKeys = r.List(mcdu, "keys"); p.McduPageKeys = r.List(mcdu, "page_keys");
                foreach (var x in p.McduPageKeys.Except(p.McduKeys)) r.Say(mcdu, "page_keys", $"'{x}' is not in 'keys:'");
            }
        }
        if (r.Part(n, "tablet") is { } tablet)
        {
            var values = new List<ProgramValue>();
            foreach (var (name, word) in r.Pairs(tablet, "tablet"))
                if (ExtraProgram.Secret(name)) r.Say(tablet, name, $"'{name}' looks like a sign-in or a code: never shared");
                else if (ExtraProgram.Type(word) is { } type) values.Add(new ProgramValue(name, type));
                else r.Say(tablet, name, $"'{word}' is not one of text, yes/no, whole, decimal");
            p.Tablet = values;
        }
        if (r.Part(n, "flight_data") is { } data)
        {
            r.Words(data, "flight_data", [.. ExtraProgram.Data, .. ExtraProgram.Routes]);
            var entries = new Dictionary<string, ProgramEntry>();
            foreach (var what in ExtraProgram.Data.Concat(ExtraProgram.Routes))
            {
                if (r.Part(data, what) is not { } line) continue;
                r.Words(line, what, "name", "type", "keys");
                string type = "";
                if (r.Text(line, "type") is { } word) { type = ExtraProgram.Type(word) ?? ""; if (type == "") r.Say(line, "type", $"'{word}' is not one of text, yes/no, whole, decimal"); }
                var keys = r.List(line, "keys");
                foreach (var k in keys.Where(k => !Regex.IsMatch(k, @"^\S.* LSK[1-6][LR]$"))) r.Say(line, "keys", $"'{k}' is not a page and a line key, like TAKE OFF LSK1L");
                if (r.Text(line, "name") is { } name) entries[what] = new ProgramEntry(name, type, keys.Where(k => Regex.IsMatch(k, @"^\S.* LSK[1-6][LR]$")).ToArray());
            }
            var missing = ExtraProgram.Data.Where(x => !entries.ContainsKey(x)).ToArray();
            if (missing.Length > 0) r.Say(n, "flight_data", $"'flight_data:' is off, it needs all its names. Missing: {string.Join(", ", missing)}");
            else p.FlightData = entries;
        }
        p.SimbriefOption = r.Text(n, "simbrief") ?? "";
        var options = r.List(n, "options");
        foreach (var x in options.Where(ExtraProgram.Secret)) r.Say(n, "options", $"'{x}' looks like a sign-in or a code: never shared");
        p.Options = options.Where(x => !ExtraProgram.Secret(x) && x != p.SimbriefOption).Distinct().ToArray();
        if (ExtraProgram.Secret(p.SimbriefOption)) p.SimbriefOption = "";
        return p;
    }

    private static ExtraTyping? ReadTyping(Reader r, YamlMappingNode n)
    {
        var t = new ExtraTyping();
        r.Words(n, "typing", "key", "field", "sides", "names", "with_clicks");
        if (r.Text(n, "key") is { } how)
        {
            if (how.StartsWith("L:", StringComparison.OrdinalIgnoreCase)) t.Key = r.Variable(n, "key", written: true) ?? "";
            else if (how.Contains("(>")) t.Press = how;                                             // a command, as in a profile
            else if (Regex.IsMatch(how, @"^H:\S+$", RegexOptions.IgnoreCase)) t.Press = $"(>{how})";
            else if (Regex.IsMatch(how, @"^[KB]:\S+$", RegexOptions.IgnoreCase)) t.Press = $"1 (>{how})";
            else r.Say(n, "key", $"'{how}' is not a key: it starts with L:, H:, B: or K:, or is a command with (> in it");
        }
        if (r.Has(n, "sides"))
        {
            var sides = r.List(n, "sides");
            if (sides.Length == 2) t.Sides = sides;
            else r.Say(n, "sides", "'sides:' has two names, the captain's and the first officer's: [L, R]");
        }
        t.Field = r.Variable(n, "field") ?? "";
        t.WithClicks = r.Flag(n, "with_clicks", false);
        if (r.Part(n, "names") is { } names)
            foreach (var (k, v) in names.Children)
                if (k is YamlScalarNode { Value: { } key } && v is YamlScalarNode { Value: { Length: > 0 } value })
                {
                    if (Keys.Contains(key, StringComparer.OrdinalIgnoreCase)) t.Names[key] = value;
                    else r.Problems.Add($"line {k.Start.Line}: '{key}' is not a key. The keys: 0-9, A-Z, {string.Join(", ", Keys.Where(x => x.Length > 1))}");
                }
        if (t.Key.Length > 0 && !(t.Key.Contains("{side}") && t.Key.Contains("{key}"))) { r.Say(n, "key", "needs {side} and {key} in it, such as L:MCDU{side}_{key}"); t.Key = ""; }
        if (t.Press is { } p && !p.Contains("{key}")) { r.Say(n, "key", "needs {key} in it, such as H:FMC_{side}_BTN_{key}"); t.Press = null; }
        if (t.WithClicks && t.Press is not null) { r.Say(n, "with_clicks", "'with_clicks:' is only for keys that are L: variables"); t.WithClicks = false; }
        if ((t.Key.Length > 0 || t.Press is not null) && t.Field.Length > 0) return t;
        r.Problems.Add($"line {n.Start.Line}: typing stays off: it needs both 'key:' and 'field:'");
        return null;
    }

    // The order is the wire format of the typed keys: both pilots need the same version. Only add at the end.
    public static readonly string[] Keys = ("0 1 2 3 4 5 6 7 8 9 A B C D E F G H I J K L M N O P Q R S T U V W X Y Z " +
        "SPACE BACKSPACE CLR ENTER ESC UP DOWN LEFT RIGHT PLUS MINUS SLASH DECIMAL " +
        "ATC CL_MENU DEST DIR_TO FPLAN INIT KBD MAILBOX MFD ND NOTEPAD OIS PERF RADNAV SEC SURV").Split(' ');

    // What a file switches on, in words.
    public IEnumerable<string> Describe()
    {
        if (Folders.Count == 0) { yield return "This file is not used."; yield break; }
        yield return $"{Name}: every aircraft whose folder name has {string.Join(" or ", Folders.Select(f => $"\"{f}\""))} in it";
        if (Program is { } program) foreach (var line in program.Lines()) yield return line;
        if (Sticks is { } s)
        {
            yield return "Both pilots fly together: " + string.Join(", ", ExtraSticks.Axes.Where((_, i) => s.Shared[i]).Select(x => x.Replace('_', ' '))) +
                         (s.Joined.Take(4).All(x => x) ? " (linked, as yokes are)" : !s.Linked ? " (added up, as sidesticks are)"
                             : $" (linked: {string.Join(", ", ExtraSticks.Axes.Where((_, i) => s.Joined[i]))}; the others added up)");
            if (s.HasPriority) yield return s.WhileHeld ? $"Priority: for as long as the priority button is held; it stays after {s.LocksAfter:0.#} s" : s.PressOnce ? "Priority: by one press of the priority button, again gives it back" : "Priority: by holding the priority button";
            yield return "Seat: the switch in FS Copilot" + (s.Seat is null ? "" : $", also written to {s.Seat}");
            if (s.Lights.Concat(s.Drawn).Any(x => x is not null) || s.Callouts)
                yield return $"Priority lights: {Count(s.Lights)}. Sticks drawn: {Count(s.Drawn)}. Callouts: {(!s.Callouts ? "no" : s.Calls.All(x => x is null) ? "yes" : $"yes, {s.Calls.Count(x => x is not null)} of 3 in the aircraft's own voice{(s.CallOff.Any(x => x) ? ", the others not at all" : "")}")}";
        }
        else yield return "Both pilots fly together: no";
        if (Program is null) yield return Typing is { } t ? $"Typing: yes (the captain's A key: {t.Command(1, "A") ?? t.Variable(1, "A")})" : "Typing: no";
        if (Levers.Count > 0) yield return "Thrust levers, whoever moved them last: " + string.Join(", ", Levers);
        foreach (var x in Switches) yield return $"Switch \"{x.Name}\": {x.Variables.Count} variable(s), {(x.On ? "on" : "off")} until the pilot changes it";
        if (Screens is { } sc) yield return $"Screens: the other pilot's mouse on {(sc.Mouse.Count > 0 ? string.Join(", ", sc.Mouse) : "none")}; {sc.Pages.Count} page value(s) kept the same";
        if (Screens?.Wasm.Count > 0) yield return "Displays drawn by the aircraft itself (WASM), mouse and clicks: " + string.Join(", ", Screens.Wasm.Select(w =>
            (w.Gauge == ExtraWasm.All ? "all of them" : w.Gauge) + (w.Numbers.Count > 0 ? " " + string.Join("+", w.Numbers) : "") + (w.Clicks ? w.Page is null ? "" : $" (waits for the page in {w.Page})" : " (the mouse only)") + (w.Follow ? " (its own cursor follows)" : "") + ((w.Captain ?? w.FirstOfficer) is not null ? " (for the pilot whose light is on)" : "")));
        if (Screens?.Tabs.Count > 0) yield return $"The same tab open on both PCs: {string.Join(", ", Screens.Tabs.Select(x => x.Screen).Distinct())}";
        if (Screens?.Avionics is { } av) yield return $"Displays compared with the other pilot's: {av.Settings.Count} setting(s) ({av.Own.Count} your own again after the session), {av.Values.Count} kind(s) of values, flight plans: {(av.Plans.Count > 0 ? "yes" : "no")}";
        if (Screens?.Typed is { } kb) yield return kb.Fields.Count > 0
            ? $"Typed line: one for each pilot, it goes to the other one with the click or ENTER on {string.Join(", ", kb.Fields)}"
            : $"Real keyboard: what is typed on {kb.Screen} goes to the other pilot";
        if (Screens?.Fields.Count > 0) yield return "Same text during a session, then your own again: " + string.Join(", ", Screens.Fields.Select(x => x.Field).Distinct());
        if (SimbriefVariable is not null) yield return "The SimBrief box of FS Copilot fills " + SimbriefVariable;
        if (Settings.Count > 0) yield return $"Aircraft settings of the pilot in control during a session, then your own again: {Settings.Count}";
        if (Screens?.Private.Count > 0) yield return "Each pilot's own, not shared: " + string.Join(", ", Screens.Private);
        yield return $"Weights from the host, after boarding: {(Weights ? "yes" : "no")}{(Boarding is null ? "" : $" (boarding runs while {Boarding} is 1)")}";
        if (Program is null) yield return $"Position follows the pilot flying: {(Position ? "yes" : "no")}";
        static string Count(string?[] four) => four.Count(x => x is not null) switch { 0 => "no", 4 => "yes", var n => $"{n} of 4" };
    }

    private sealed class Reader
    {
        public readonly List<string> Problems = [];

        private static YamlNode? Get(YamlMappingNode n, string key) =>
            n.Children.FirstOrDefault(c => c.Key is YamlScalarNode k && string.Equals(k.Value, key, StringComparison.OrdinalIgnoreCase)).Value;

        public bool Has(YamlMappingNode n, string key) => Get(n, key) is not null;

        public void Say(YamlMappingNode n, string key, string what) => Problems.Add($"line {(Get(n, key) ?? n).Start.Line}: {what}");

        public void Words(YamlMappingNode n, string part, params string[] known)
        {
            foreach (var k in n.Children.Keys)
            {
                var word = (k as YamlScalarNode)?.Value ?? "";
                if (known.Contains(word, StringComparer.OrdinalIgnoreCase)) continue;
                var near = known.OrderBy(x => Distance(x, word.ToLowerInvariant())).First();
                Problems.Add($"line {k.Start.Line}: '{word}' is not known{(part.Length > 0 ? $" in '{part}:'" : "")}. " +
                             (Distance(near, word.ToLowerInvariant()) <= 3 ? $"Is it '{near}'?" : $"The words here: {string.Join(", ", known)}"));
            }
        }

        public string? Text(YamlMappingNode n, string key)
        {
            var v = Get(n, key);
            if (v is null or YamlScalarNode { Value: null or "" or "~" or "null" }) return null;
            if (v is YamlScalarNode s) return s.Value!.Trim();
            Say(n, key, $"'{key}:' takes one value");
            return null;
        }

        public string[] List(YamlMappingNode n, string key) => Get(n, key) switch
        {
            YamlSequenceNode q => q.Children.OfType<YamlScalarNode>().Select(x => x.Value?.Trim() ?? "").Where(x => x.Length > 0).ToArray(),
            YamlScalarNode { Value: { Length: > 0 } v } => v.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            _ => []
        };

        // "A" would match nearly every aircraft there is.
        public bool Long(string folder, YamlMappingNode root)
        {
            if (folder.Length >= 3) return true;
            Say(root, "aircraft", $"'{folder}' is too short: it would match other aircraft too");
            return false;
        }

        public double Number(YamlMappingNode n, string key, double otherwise, double least, double most)
        {
            if (Text(n, key) is not { } v) return otherwise;
            if (double.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) && d >= least && d <= most) return d;
            Say(n, key, $"'{key}:' is a number from {least:0.#} to {most:0.#}");
            return otherwise;
        }

        public bool Flag(YamlMappingNode n, string key, bool otherwise)
        {
            if (Text(n, key) is not { } v) return otherwise;
            switch (v.ToLowerInvariant())
            {
                case "true" or "yes" or "on": return true;
                case "false" or "no" or "off": return false;
            }
            Say(n, key, $"'{key}:' is yes or no");
            return otherwise;
        }

        // Lines of the kind "name: word".
        public IEnumerable<(string Name, string Word)> Pairs(YamlMappingNode n, string part)
        {
            foreach (var (k, v) in n.Children)
                if (k is YamlScalarNode { Value: { Length: > 0 } name } && v is YamlScalarNode { Value: { Length: > 0 } word }) yield return (name, word.Trim());
                else Problems.Add($"line {k.Start.Line}: in '{part}:' each line is a name and its type");
        }

        // A part with lines of its own. "controls: yes", or nothing after it, is the part as it comes.
        public YamlMappingNode? Part(YamlMappingNode n, string key)
        {
            switch (Get(n, key))
            {
                case null: return null;
                case YamlMappingNode m: return m;
                case YamlScalarNode s when (s.Value ?? "").ToLowerInvariant() is "" or "~" or "yes" or "true" or "on": return new YamlMappingNode();
                case YamlScalarNode s when s.Value!.ToLowerInvariant() is "no" or "false" or "off": return null;
            }
            Say(n, key, $"'{key}:' has its own lines under it, or yes or no");
            return null;
        }

        // Everything in a list, names and parts with lines of their own alike.
        public IEnumerable<YamlNode> Items(YamlMappingNode n, string key) => Get(n, key) switch
        {
            YamlSequenceNode q => q.Children,
            YamlMappingNode m => [m],
            _ => List(n, key).Select(x => new YamlScalarNode(x))
        };

        // The parts of a list, each with lines of its own. One alone needs no list.
        public IEnumerable<YamlMappingNode> Each(YamlMappingNode n, string key, string first = "name")
        {
            switch (Get(n, key))
            {
                case null or YamlScalarNode { Value: null or "" }: return [];
                case YamlMappingNode one: return [one];
                case YamlSequenceNode q when q.Children.All(c => c is YamlMappingNode): return q.Children.Cast<YamlMappingNode>().ToArray();
            }
            Say(n, key, $"'{key}:' is a list: each one starts with '- {first}:'");
            return [];
        }

        // A name as in a profile's get: any kind, or a start ending in *.
        public bool Shared(YamlMappingNode n, string key, string name)
        {
            if (Regex.IsMatch(name, @"^[A-Z]:.{2,}$", RegexOptions.IgnoreCase) && !name.Contains(',')) return true;
            Say(n, key, $"'{name}' is not a variable as it stands in the profile after 'get:' (without the unit)");
            return false;
        }

        public string? Variable(YamlMappingNode n, string key, bool written = false)
        {
            if (Text(n, key) is not { } v) return null;
            if (Regex.IsMatch(v, written ? @"^[LT]:[^\s,()>][^,()>]*$" : @"^[LAT]:\S.*$", RegexOptions.IgnoreCase)) return v;
            Say(n, key, $"'{v}' is not a variable FsCopilotExtras can use: it starts with L:{(written ? "" : " (or A:)")}");
            return null;
        }

        // L:NAME, or L:NAME = 34 when it has to have a value of its own.
        public (string? Variable, double Value) VariableAndValue(YamlMappingNode n, string key)
        {
            if (Text(n, key) is { } v && Regex.Match(v, @"^(?<name>L:[^\s,()>=][^,()>=]*?)\s*=\s*(?<value>-?\d+(\.\d+)?)$", RegexOptions.IgnoreCase) is { Success: true } m)
                return (m.Groups["name"].Value, double.Parse(m.Groups["value"].Value, System.Globalization.CultureInfo.InvariantCulture));
            return (Variable(n, key, written: true), 1);
        }

        // K:NAME, an event that takes the value.
        public string? Event(YamlMappingNode n, string key)
        {
            if (Text(n, key) is not { } v) return null;
            if (Regex.IsMatch(v, @"^[KB]:[^\s,()>]+$", RegexOptions.IgnoreCase)) return v;
            Say(n, key, $"'{v}' is not an event that takes a value: it starts with K: or B:");
            return null;
        }

        private static int Distance(string a, string b)
        {
            var d = new int[a.Length + 1, b.Length + 1];
            for (var i = 0; i <= a.Length; i++) d[i, 0] = i;
            for (var j = 0; j <= b.Length; j++) d[0, j] = j;
            for (var i = 1; i <= a.Length; i++)
                for (var j = 1; j <= b.Length; j++)
                    d[i, j] = Math.Min(Math.Min(d[i - 1, j], d[i, j - 1]) + 1, d[i - 1, j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            return d[a.Length, b.Length];
        }
    }
}

// The files of the Extras folder, read again whenever one changes.
public sealed class ExtraFiles(string folder)
{
    private sealed record Entry(DateTime Saved, long Size, ExtraAircraft Now);
    private readonly Dictionary<string, Entry> _files = new(StringComparer.OrdinalIgnoreCase);
    private volatile IReadOnlyList<ExtraAircraft> _all = [];
    public IReadOnlyList<ExtraAircraft> All => _all;

    // Looks at the folder, true when something an aircraft uses is different. A file that didn't change keeps its
    // object. One saved with a mistake that makes it unreadable keeps what it said before, so an edit in flight
    // can never take the controls away half way through.
    public bool Refresh(Action<string>? say = null)
    {
        var changed = false;
        var found = Directory.Exists(folder) ? new DirectoryInfo(folder).GetFiles("*.yaml") : [];
        foreach (var gone in _files.Keys.Except(found.Select(f => f.Name), StringComparer.OrdinalIgnoreCase).ToArray())
        {
            _files.Remove(gone);
            say?.Invoke($"Extras: {gone} is gone");
            changed = true;
        }
        foreach (var f in found)
        {
            var had = _files.GetValueOrDefault(f.Name);
            if (had is not null && had.Saved == f.LastWriteTimeUtc && had.Size == f.Length) continue;
            string text;
            try { text = File.ReadAllText(f.FullName); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }   // being saved: next time
            var now = ExtraAircraft.Parse(text, f.Name);
            foreach (var p in now.Problems) say?.Invoke($"Extras: {f.Name}, {p}");
            if (now.Folders.Count == 0 && had is { Now.Folders.Count: > 0 })
            {
                say?.Invoke($"Extras: {f.Name} can't be used as it is: what it said before stays");
                _files[f.Name] = had with { Saved = f.LastWriteTimeUtc, Size = f.Length };
                continue;
            }
            say?.Invoke($"Extras: {f.Name} read");
            _files[f.Name] = new Entry(f.LastWriteTimeUtc, f.Length, now);
            changed = true;
        }
        if (changed) _all = _files.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase).Select(x => x.Value.Now).ToArray();
        return changed;
    }
}

namespace FsCopilot.Simulation;

// Compiled into the FsCopilotExtras helper too: only plain .NET and YamlDotNet here.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

// One value of the aircraft's own program. Type: String, Boolean, Int or Float.
public sealed record ProgramValue(string Name, string Type);

// Something the flight computers hold. Type "" can only be typed on an MCDU.
public sealed record ProgramEntry(string Name, string Type, IReadOnlyList<string> Keys);

// The "program:" part of an Extras file: an aircraft that is flown by a program of its own beside the simulator
// (the Fenix). Here are the names, what is done with them is in FenixSync\.
public sealed class ExtraProgram
{
    // What stands in the place of a name that isn't in the file: a variable nobody ever sets.
    public const string None = "FSC_NOT_USED";
    public static readonly string[] Kinds = ["fenix"];

    // The names each part needs, as "line.word". All of them, or the part is off.
    public static readonly IReadOnlyDictionary<string, string[]> Parts = new Dictionary<string, string[]>
    {
        ["external_power"] = ["button", "on", "available", "lamp_test"],
        ["autobrake"] = ["lo.button", "lo.on", "med.button", "med.on", "max.button", "max.on"],
        ["fcu"] =
        [
            "power", "loc", "appr",
            "speed.knob", "speed.push", "speed.window", "speed.dashes", "speed.managed", "speed.mach_button", "speed.mach",
            "heading.knob", "heading.push", "heading.window", "heading.dashes", "heading.managed", "heading.track_button", "heading.track",
            "altitude.knob", "altitude.push", "altitude.window", "altitude.step",
            "vertical_speed.knob", "vertical_speed.push", "vertical_speed.window", "vertical_speed.dashes",
            "baro_left.knob", "baro_left.push", "baro_left.hpa", "baro_left.inches", "baro_left.in_inches", "baro_left.std",
            "baro_right.knob", "baro_right.push", "baro_right.hpa", "baro_right.inches", "baro_right.in_inches", "baro_right.std",
        ],
    };
    // What the flight computers hold, in the order of FenixSync\Fms.cs.
    public static readonly string[] Data = ["v1", "vr", "v2", "flex", "flaps", "trim", "shift", "from", "alternate", "cruise", "landing_flaps", "to", "phase"];
    // The active route as text, for the arrival and the departure. A file without them is still complete.
    public static readonly string[] Routes = ["route", "departure"];

    public string Kind { get; internal set; } = "";
    internal readonly Dictionary<string, string> Names = new(StringComparer.OrdinalIgnoreCase);
    public bool Has(string part) => Names.ContainsKey(part + "." + Parts[part][0]);
    // Without its L:, as "fcu.speed.knob".
    public string Variable(string path) => Names.GetValueOrDefault(path, None);

    // Knobs and buttons of the audio panels: each pilot's own, unless both switch the sharing on.
    public IReadOnlyList<string> AudioPanels { get; internal set; } = [];
    // L:S_CDU{side}_KEY_{key}
    public string McduKey { get; internal set; } = "";
    public string McduDisplay { get; internal set; } = "";
    public IReadOnlyList<string> McduKeys { get; internal set; } = [];
    public IReadOnlyList<string> McduPageKeys { get; internal set; } = [];
    // What the tablet keeps the same.
    public IReadOnlyList<ProgramValue> Tablet { get; internal set; } = [];
    public IReadOnlyDictionary<string, ProgramEntry> FlightData { get; internal set; } = new Dictionary<string, ProgramEntry>();
    public bool HasFlightData => Data.All(FlightData.ContainsKey);
    // The program's own settings: the pilot's who made the session, then each pilot's own again.
    public IReadOnlyList<string> Options { get; internal set; } = [];
    public string SimbriefOption { get; internal set; } = "";

    // text, yes/no, whole, decimal, as they are written in the file.
    public static string? Type(string word) => word.ToLowerInvariant() switch
    {
        "text" => "String", "yes/no" => "Boolean", "whole" => "Int", "decimal" => "Float", _ => null
    };

    // Never asked for and never shared, whatever the file says: sign-ins, codes and keys.
    public static bool Secret(string name) => Regex.IsMatch(name, "token|password|secret|hoppie|pushover|navigraph|api_?key|logon", RegexOptions.IgnoreCase);

    public IEnumerable<string> Lines()
    {
        yield return $"It has a program of its own ({Kind}). Kept the same on both PCs:";
        yield return "  external power " + Say(Has("external_power")) + ", autobrake " + Say(Has("autobrake")) + ", FCU and altimeters " + Say(Has("fcu"));
        yield return $"  MCDU keys: {(McduKeys.Count == 0 ? "no" : McduKeys.Count)}, flight data {Say(HasFlightData)}, tablet values: {Tablet.Count}, aircraft options for the session: {Options.Count}, SimBrief ID {Say(SimbriefOption != "")}";
        static string Say(bool yes) => yes ? "yes" : "no";
    }
}

namespace FsCopilot.Simulation;

using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

public enum CrewPost { Pilot, Engineer, Navigator, Radio, Observer }

// What a control belongs to. A role may or may not work each of these (the Crew tab).
[Flags]
public enum CrewArea
{
    None = 0,
    Engines = 1,
    Fuel = 2,
    Electrics = 4,
    Systems = 8,
    Autopilot = 16,
    Navigation = 32,
    Radios = 64,
    Flight = 128,
    Lights = 256,
    Doors = 512,
    Screens = 1024,
    Other = 2048,
    Yoke = 4096,
    Atc = 8192,
    All = 16383
}

/// <summary>
/// What everybody may work: a role comes with its areas, and one person can be given others. A pilot has all of them
/// unless told otherwise.
/// </summary>
public sealed record CrewAccess(CrewArea Engineer, CrewArea Navigator, CrewArea Radio)
{
    private const CrewArea Everyone = CrewArea.Lights | CrewArea.Screens | CrewArea.Other;

    public static readonly CrewAccess Usual = new(
        Everyone | CrewArea.Engines | CrewArea.Fuel | CrewArea.Electrics | CrewArea.Systems | CrewArea.Doors,
        Everyone | CrewArea.Navigation,
        Everyone | CrewArea.Radios | CrewArea.Atc);

    /// <summary>Who doesn't have what comes with the role. For this session only, so never saved.</summary>
    [JsonIgnore]
    public IReadOnlyDictionary<string, CrewArea> People { get; init; } = new Dictionary<string, CrewArea>();

    public CrewArea Of(string peer, CrewPost role) => role == CrewPost.Observer ? CrewArea.None : People.TryGetValue(peer, out var own) ? own : Of(role);

    public CrewAccess With(string peer, CrewPost role, CrewArea area, bool on)
    {
        var now = on ? Of(peer, role) | area : Of(peer, role) & ~area;
        var people = new Dictionary<string, CrewArea>(People);
        if (now == Of(role)) people.Remove(peer); else people[peer] = now;
        return this with { People = people };
    }

    public CrewArea Of(CrewPost role) => role switch
    {
        CrewPost.Engineer => Engineer,
        CrewPost.Navigator => Navigator,
        CrewPost.Radio => Radio,
        CrewPost.Observer => CrewArea.None,      // never any, whatever is ticked
        _ => CrewArea.All
    };

    public CrewAccess With(CrewPost role, CrewArea area, bool on)
    {
        var now = on ? Of(role) | area : Of(role) & ~area;
        return role switch
        {
            CrewPost.Engineer => this with { Engineer = now },
            CrewPost.Navigator => this with { Navigator = now },
            CrewPost.Radio => this with { Radio = now },
            _ => this
        };
    }
}

/// <summary>
/// Finds the area of a control from its name. Many aircraft only number their switches (L:dc6_511_obj), so what the
/// profile's author wrote next to the line, then the heading above it, is read too. area: on the line counts more than
/// all of them.
/// </summary>
public static partial class CrewAreas
{
    public static readonly IReadOnlyList<(CrewArea Area, string Name, string What)> Listed =
    [
        (CrewArea.Yoke, "Flight controls", "yoke, rudder, brakes: taking control"),
        (CrewArea.Engines, "Engines", "throttles, mixture, propellers, starters, APU"),
        (CrewArea.Fuel, "Fuel", "pumps, valves, tanks, crossfeed"),
        (CrewArea.Electrics, "Electrics", "batteries, generators, buses, breakers"),
        (CrewArea.Systems, "Air, hydraulics, ice", "bleed, pressurization, hydraulics, anti-ice, fire"),
        (CrewArea.Navigation, "Navigation", "NAV radios, FMS, GPS, INS, altimeters"),
        (CrewArea.Radios, "Radios", "COM, transponder, audio panels"),
        (CrewArea.Atc, "Talking to ATC", "through BeyondATC or another ATC app in the session"),
        (CrewArea.Autopilot, "Autopilot", "autopilot, flight director, autothrottle"),
        (CrewArea.Flight, "Flaps, gear, trim", "and spoilers"),
        (CrewArea.Lights, "Lights", "inside and outside"),
        (CrewArea.Doors, "Doors and loading", "exits, payload, ground equipment"),
        (CrewArea.Screens, "Screens and tablets", "clicks on displays and EFBs"),
        (CrewArea.Other, "Everything else", "switches that fit none of these")
    ];

    public static string Name(CrewArea area) => Listed.FirstOrDefault(l => l.Area == area).Name ?? area.ToString();
    public static string Name(CrewPost role) => role switch
    {
        CrewPost.Engineer => "Flight Engineer",
        CrewPost.Navigator => "Navigator",
        CrewPost.Radio => "Radio Operator",
        CrewPost.Observer => "Observer",
        _ => "Pilot"
    };

    // The first that fits counts: "fuel pump heater" is fuel, "engine fire" is fire, "nav light" is a light.
    // A word ending in * only has to start like this, *in between* may be anywhere in the word, several words follow
    // each other.
    private static readonly (CrewArea Area, string[] Words)[] Order =
    [
        (CrewArea.Lights, ["LIGHT*", "LT", "LTS", "LAMP*", "STROBE*", "BEACON", "DIM*", "BRT", "BRIGHT*", "POTENTIOMETER", "ILLUM*", "FLOOD*"]),
        (CrewArea.Autopilot, ["AUTOPILOT", "AP", "AFCS", "AFDS", "FCU", "MCP", "FD", "ABSU", "ATHR", "AUTOTHROTTLE", "AUTO THROTTLE", "AUTOTHRUST", "AUTO THRUST", "FLIGHT DIRECTOR", "GYRO PILOT"]),
        (CrewArea.Fuel, ["*FUEL*", "XFEED*", "CROSSFEED*", "CROSS FEED", "TANK*", "JETTISON", "BOOST PUMP"]),
        (CrewArea.Flight, ["SPEEDBRAKE*", "SPEEDBRK*", "SPEED BRAKE*", "AIRBRAKE*"]),      // no wheel brakes
        (CrewArea.Systems, ["ANTIICE*", "DEIC*", "AICE", "ICE", "ICING", "HYD*", "*BLEED*", "PACK*", "PRESSUR*", "OXY*", "FIRE*", "*EXTINGUISH*", "PITOT*", "WIPER*", "HEAT*", "HTR*", "AIRCOND*", "AIR COND*", "PNEUMATIC*", "VENT*", "SMOKE", "CABIN ALT*", "CABIN PRESS*", "CAB PRESS", "CABIN TEMP", "AIR TEMP", "SARD", "OUTFLOW*"]),
        (CrewArea.Electrics, ["BATT*", "BAT", "GENERATOR*", "GEN", "ALTERNATOR*", "BUS*", "ELEC*", "AVIONICS", "INVERTER*", "CIRCUIT*", "BREAKER*", "CB", "IDG", "TRU", "VOLT*", "AMMETER", "AMPS", "EXT PWR", "EXT POWER", "EXTERNAL POWER", "GROUND POWER", "GND PWR", "GPU", "RAT"]),
        (CrewArea.Radios, ["COM", "COMM", "VHF*", "UHF*", "HF", "XPDR*", "XPNDR*", "TRANSPONDER*", "SQUAWK*", "TCAS*", "INTERCOM*", "ACP*", "RMP*", "AUDIO*", "SELCAL*", "SPEAKER*", "SPKR*", "MARKER*", "MIC", "RADIO*", "VOLUME*", "VOL", "ATC", "SATCOM", "CVR", "TRANSMITTER*", "SOUND"]),
        (CrewArea.Navigation, ["NAV", "VOR*", "ILS", "ADF*", "DME*", "OBS", "CRS", "COURSE", "GPS*", "FMS*", "FMC*", "*CDU*", "INS", "IRS", "ADIRS", "IRU", "DOPPLER*", "NVU*", "TACAN*", "GNS*", "GTN*", "CIVA*", "LORAN*", "EFIS*", "ND", "MFD*", "PFD*", "HSI*", "RMI*", "ARK", "UNS", "RADAR*", "WXR*", "TERR*", "KOHLSMAN*", "ALTIMETER*", "BARO*", "HEADING INDICATOR", "WP", "COMPASS*", "KURSMP*", "AS 430", "AS 530", "KLN", "VBE", "TKS", "MGV", "BKK", "PMS", "FPCDU"]),
        (CrewArea.Engines, ["*THROTTLE*", "THR", "THRUST*", "MIXTURE*", "PROP", "PROPS", "PROPELLER*", "COWL*", "STARTER*", "IGN*", "MAGNETO*", "ENG", "ENGINE*", "ENGS", "APU*", "FADEC*", "REVERS*", "EPR", "OIL", "FEATHER*", "AUTOFEATHER*", "PRIMER*", "CARB*", "SUPERCHARGER*", "BLOWER*", "MANIFOLD*", "TORQUE*", "RPM", "POWER LEVER*", "CONDITION LEVER*"]),
        (CrewArea.Yoke, ["*BRAKE*", "YOKE*", "STEER*", "TILLER*", "STICK*", "SIDESTICK*", "RUDDER PEDAL*", "RUDDER POSITION", "AILERON POSITION", "ELEVATOR POSITION"]),
        (CrewArea.Flight, ["FLAP*", "SLAT*", "GEAR*", "SPOILER*", "*TRIM*", "RUDDER*", "AILERON*", "ELEVATOR*", "TAILWHEEL*", "STAB"]),
        (CrewArea.Doors, ["DOOR*", "EXIT*", "INTERACTIVE POINT", "PAYLOAD*", "CARGO*", "CHOCK*", "COVER ON", "JETWAY*", "STAIR*", "BOARDING", "FSDT*", "GSX*"])
    ];

    [GeneratedRegex(@"[A-Z]+(?![a-z])|[A-Z]?[a-z]+|\d+")]
    private static partial Regex Word();

    public static CrewArea Of(string name, string? comment = null, string? heading = null)
    {
        // "L:1:NAME" and "A:": the letters before the colon are no word of it.
        var at = name.LastIndexOf(':') is var i and > 0 && !char.IsDigit(name[^1]) ? name[(i + 1)..] : name.Length > 2 && name[1] == ':' ? name[2..] : name;
        var area = Read(at);
        if (area == CrewArea.Other && comment != null) area = Read(comment);
        if (area == CrewArea.Other && heading != null) area = Read(heading);
        return area;
    }

    // "engines" -> Engines, for area: in a profile. Null: no such area.
    public static CrewArea? Parse(string? text) =>
        Enum.TryParse<CrewArea>(text?.Trim(), true, out var area) && Listed.Any(l => l.Area == area) ? area : null;

    private static CrewArea Read(string text)
    {
        var words = Word().Matches(text).Select(m => m.Value.ToUpperInvariant()).ToArray();
        foreach (var (area, wanted) in Order)
            foreach (var want in wanted)
            {
                var parts = want.Split(' ');
                for (var w = 0; w + parts.Length <= words.Length; w++)
                    if (parts.Select((p, k) => Fits(words[w + k], p)).All(x => x)) return area;
            }
        return CrewArea.Other;
    }

    private static bool Fits(string word, string want) =>
        want[0] == '*' ? word.Contains(want.Trim('*'), StringComparison.Ordinal)
        : want[^1] == '*' ? word.StartsWith(want[..^1], StringComparison.Ordinal)
        : word == want;
}

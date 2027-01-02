namespace FsCopilot.Simulation;

/// <summary>
/// Displays drawn by the aircraft's own program (a .wasm file), as an Extras file lists them: "screens: wasm:".
/// They all have the same name for the simulator, so one goes by its gauge and its place among those of that gauge
/// (DU#2), which is the same on every PC. The panel names (VCockpit53) aren't.
/// </summary>
/// <param name="Gauge">The gauge's name, or * for all of them.</param>
/// <param name="Numbers">Which ones of that gauge. Empty: all.</param>
/// <param name="Page">A variable that says which page is open; a click waits for the page it was made on.</param>
/// <param name="Hover">Tell the display that a mouse came onto it before a click.</param>
/// <param name="Clicks">No: only the other pilot's mouse is shown. For a display that takes a click where this PC's own
/// mouse is, not where it's told (the C919): the other pilot's click would press what is under this pilot's mouse.</param>
/// <param name="Follow">The display's own cursor goes where the other pilot's mouse is (the PMDG 777's lower display).</param>
/// <param name="Captain">The light that says the captain's cursor is here. With it or the next one, only that pilot's mouse works.</param>
/// <param name="FirstOfficer">The same for the first officer.</param>
public sealed record ExtraWasm(string Gauge, IReadOnlyList<int> Numbers, string? Page = null, bool Hover = true, bool Clicks = true, bool Follow = false,
    string? Captain = null, string? FirstOfficer = null)
{
    public const string All = "*";

    public bool Has(string gauge, int number) =>
        (Gauge == All || Gauge.Equals(gauge, StringComparison.OrdinalIgnoreCase)) && (Numbers.Count == 0 || Numbers.Contains(number));

    // DU#2 is display 2 of the gauge DU. Null for anything else.
    public static (string Gauge, int Number)? Read(string key)
    {
        var at = key.LastIndexOf('#');
        return at > 0 && int.TryParse(key.AsSpan(at + 1), out var n) && n > 0 ? (key[..at], n) : null;
    }

    public static bool Has(IReadOnlyList<ExtraWasm> wanted, string key) =>
        wanted.Count > 0 && Read(key) is var (gauge, number) && wanted.FirstOrDefault(w => w.Has(gauge, number))?.Clicks == true;
}

namespace FsCopilot.Simulation;

using Connection;

// What the bridge is told about one of them.
public sealed record WasmDisplay(string Key, string? Page, bool Hover, bool Clicks = true, bool Follow = false,
    string? Captain = null, string? FirstOfficer = null);

public static class WasmDisplays
{
    // Some aircraft run a program without a picture as a display of 1x1, such as Navigraph's data.
    private static bool Seen(ScreenEvent s) => s.Gauge.Length > 0 && !(s.W is > 0 and < 32);

    /// <summary>By the address on this PC. The first line that fits a display counts.</summary>
    /// <param name="ordered">The displays found, numbered by <see cref="Screens.Ordered"/>.</param>
    public static Dictionary<string, WasmDisplay> Pick(IReadOnlyList<ExtraWasm> wanted, IEnumerable<ScreenEvent> ordered)
    {
        var found = new Dictionary<string, WasmDisplay>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in ordered)
            if (Seen(s) && wanted.FirstOrDefault(w => w.Has(s.Gauge, s.Order)) is { } w)
                found[s.Instrument] = new WasmDisplay(Screens.PortableKey(s), w.Page?.Replace("{number}", s.Order.ToString()), w.Hover, w.Clicks, w.Follow, w.Captain, w.FirstOfficer);
        return found;
    }

    // Is every display that is asked for by name there?
    public static bool Complete(IReadOnlyList<ExtraWasm> wanted, IReadOnlyCollection<ScreenEvent> ordered) =>
        wanted.All(w => w.Numbers.Count == 0
            ? ordered.Any(s => Seen(s) && w.Has(s.Gauge, s.Order))
            : w.Numbers.All(n => ordered.Any(s => s.Gauge.Length > 0 && s.Order == n && w.Has(s.Gauge, n))));

    // For the log: "DU (8), ISIS (1)". Null when the aircraft has none.
    public static string? List(IEnumerable<ScreenEvent> ordered)
    {
        var text = string.Join(", ", ordered.Where(Seen).GroupBy(s => s.Gauge, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase).Select(g => $"{g.Key} ({g.Count()})"));
        return text.Length == 0 ? null : text;
    }
}

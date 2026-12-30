namespace FsCopilot.Simulation;

using System.Globalization;
using System.IO;

// This pilot's own aircraft options while the other pilot's are in use: own-options.txt beside the executable. A
// value is written here before it's overwritten in the aircraft, and removed only once it's seen back there, so a
// crash of the app or the sim can't lose it.
public sealed class OwnOptions(string path)
{
    public static readonly string DefaultPath = Path.Combine(AppContext.BaseDirectory, "own-options.txt");

    private readonly Lock _lock = new();
    private Dictionary<(string Profile, string Name), object>? _values;

    public object? Get(string profile, string name)
    {
        lock (_lock) return Values().GetValueOrDefault((profile, name));
    }

    // Keeps the value and writes the file. The first one kept stays: later ones are the other pilot's.
    public void Put(string profile, string name, object value)
    {
        lock (_lock) if (Values().TryAdd((profile, name), value)) Write();
    }

    public void Remove(string profile, IEnumerable<string> names)
    {
        lock (_lock)
        {
            var removed = false;
            foreach (var name in names) removed |= Values().Remove((profile, name));
            if (removed) Write();
        }
    }

    // True when the aircraft has the pilot's own value again. It may have moved on a little since (wear grows all
    // the time) and the sim keeps it less precisely, so near enough counts.
    public static bool Back(object? now, object own, object? before)
    {
        if (now is null) return false;
        if (now is string || own is string) return Text(now) == Text(own);
        double n = Number(now), o = Number(own), off = Math.Abs(n - o);
        return off <= 1e-5 * Math.Max(1, Math.Abs(o)) || (before is not null and not string && off < 0.01 * Math.Abs(Number(before) - o));
    }

    private Dictionary<(string, string), object> Values()
    {
        if (_values != null) return _values;
        _values = new();
        try
        {
            if (!File.Exists(path)) return _values;
            foreach (var line in File.ReadAllLines(path))
            {
                var p = line.Split('\t', 4);
                if (p.Length < 4) continue;
                if (p[2] == "s") _values[(p[0], p[1])] = p[3];
                else if (double.TryParse(p[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var number)) _values[(p[0], p[1])] = number;
            }
        }
        catch (Exception e) { Log.Error(e, "[Options] Could not read {Path}", path); }
        return _values;
    }

    private void Write()
    {
        try
        {
            if (_values!.Count == 0) { File.Delete(path); return; }
            var lines = _values.Select(v => $"{v.Key.Profile}\t{v.Key.Name}\t{(v.Value is string ? "s" : "n")}\t{(v.Value is string ? v.Value : Number(v.Value).ToString("R", CultureInfo.InvariantCulture))}");
            // Whole or not at all: a crash while writing leaves the previous file.
            File.WriteAllLines(path + ".tmp", lines);
            File.Move(path + ".tmp", path, overwrite: true);
        }
        catch (Exception e) { Log.Error(e, "[Options] Could not write {Path}", path); }
    }

    private static string Text(object value) => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
    private static double Number(object value) => Convert.ToDouble(value, CultureInfo.InvariantCulture);
}

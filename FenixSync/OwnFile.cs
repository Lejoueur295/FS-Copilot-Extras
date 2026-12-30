using System.Text.Json;
using System.Text.Json.Nodes;

namespace FenixSync;

public sealed record Mine(string Value, string Source, string Applied);

// Puts the pilot's own options back in Fenix's settings file. Only for when Fenix is closed: then its own service
// can't do it, and whoever closes the simulator before FS Copilot would keep the other pilot's options.
public static class OwnFile
{
    public static string Default => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Fenix", "FenixSim A320", "settings.json");

    // The new text of the file, or null when it isn't the file we know. back: the options that were changed.
    public static string? PutBack(string text, IReadOnlyDictionary<string, Mine> mine, List<string> back)
    {
        JsonObject o, old; try { if (JsonNode.Parse(text) is not JsonObject x) return null; o = x; old = (JsonObject)JsonNode.Parse(text)!; } catch (Exception e) when (e is JsonException or ArgumentException) { return null; }
        foreach (var (k, m) in mine)
        {
            // Not what this program wrote: the pilot changed it since, and keeps it.
            if (o[k] is not JsonValue v || !v.TryGetValue(out string? have) || !Same(have, m.Applied) || Same(m.Applied, m.Value) && m.Source == "UserFile") continue;
            if (m.Source == "UserFile") o[k] = m.Value is "True" or "False" ? m.Value.ToLowerInvariant() : m.Value; else o.Remove(k);
            back.Add(k);
        }
        var s = o.ToJsonString(new JsonSerializerOptions { WriteIndented = true }).ReplaceLineEndings(text.Contains("\r\n") ? "\r\n" : "\n");
        // Read it back: everything else must be exactly what it was.
        var check = (JsonObject)JsonNode.Parse(s)!;
        return old.All(x => back.Contains(x.Key) || JsonNode.DeepEquals(x.Value, check[x.Key])) && check.All(x => old.ContainsKey(x.Key)) ? s : null;
    }
    static bool Same(string? a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    // True when the file is right now: the pilot's own options are back, or there was nothing to do.
    public static bool PutBack(string path, IReadOnlyDictionary<string, Mine> mine, Action<string> log)
    {
        try
        {
            if (!File.Exists(path)) return false;
            var back = new List<string>(); if (PutBack(File.ReadAllText(path), mine, back) is not { } s) { log("options: Fenix's settings file looks different, left alone"); return false; }
            if (back.Count > 0)
            {
                File.WriteAllText(path + ".fsc", s);
                try { File.Replace(path + ".fsc", path, null); } finally { File.Delete(path + ".fsc"); }
            }
            foreach (var k in back) log($"options: {(k == Options.Sb ? "SimBrief ID" : k)} put back to your own (Fenix is closed)");
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log("options: Fenix's settings file cannot be changed now: " + e.GetType().Name); return false; }
    }
}

// Where this PC's own options are kept while the other pilot's are used: one place for every version and folder of
// the app.
public sealed class OwnCopy(string folder, string beside)
{
    string Mine => Path.Combine(folder, "fenix-my-settings.json");
    // beside: the copy that older versions left next to the program.
    public string? Load()
    {
        try { return File.Exists(Mine) ? File.ReadAllText(Mine) : File.Exists(beside) ? File.ReadAllText(beside) : null; } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }
    public void Save(string s)
    {
        if (s == "") File.Delete(Mine); else { Directory.CreateDirectory(folder); File.WriteAllText(Mine + ".new", s); File.Move(Mine + ".new", Mine, true); }
        File.Delete(beside);
    }
}

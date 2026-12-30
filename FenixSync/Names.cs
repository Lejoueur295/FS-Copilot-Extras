using FsCopilot.Simulation;

namespace FenixSync;

// The Fenix's own names, from the "program:" part of its file in the Extras folder. Read once: the lists stay the
// same for as long as FenixSync runs.
public static class Names
{
    static ExtraAircraft? _file; static volatile bool _looked; static readonly object Look = new();
    // Set by tests before anything else is used, otherwise the file beside the program.
    public static ExtraAircraft? File
    {
        // "Looked" only once the file is there: a second thread that asked meanwhile got none, and what it built
        // from that stayed empty.
        get { if (!_looked) lock (Look) if (!_looked) { _file = ExtraAircraft.WithProgram("fenix"); _looked = true; } return _file; }
        set { lock (Look) { _file = value; _looked = true; } }
    }
    static readonly ExtraProgram Empty = new();
    public static ExtraProgram All => File?.Program ?? Empty;
    public static string V(string path) => All.Variable(path);
    public static bool Has(string part) => All.Has(part);
    // The variable of an MCDU key: side 1 or 2.
    public static string Key(int side, string key) => All.McduKey == "" ? "L:" + ExtraProgram.None : All.McduKey.Replace("{side}", side.ToString()).Replace("{key}", key);
    public static string Display(int side) => All.McduDisplay.Replace("{side}", side.ToString());

    // The same number on both PCs when both have the same tablet values in the same order: they travel by their
    // place in the list.
    public static readonly Lazy<string> Lists = new(() =>
    {
        uint h = 2166136261; foreach (char c in string.Join('|', All.Tablet.Select(v => v.Name + ":" + v.Type))) h = (h ^ c) * 16777619; return h.ToString("x8");
    });
}

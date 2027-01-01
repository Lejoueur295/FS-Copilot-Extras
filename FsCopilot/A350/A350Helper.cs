namespace FsCopilot.A350;

using System.Diagnostics;
using System.Globalization;

// The A350 extras (A350Keys) are the "a350" mode of FsCopilotExtras.exe, next to FsCopilot.exe: keyboard typing
// and dual input. FS Copilot starts it hidden, stops it on exit, and edits its settings (A350Keys.ini), which
// A350Keys reads again within a second of a change.
public static class A350Helper
{
    static Process? _proc;
    static string Dir => AppContext.BaseDirectory;
    public static string ExePath => Path.Combine(Dir, "FsCopilotExtras.exe");
    static string IniPath => Path.Combine(Dir, "A350Keys.ini");
    public static bool Available => File.Exists(ExePath);

    public static event Action? Changed;

    // Aircraft with a file in Extras\: the iniBuilds A350 and A380 (not FlyByWire's), and any a pilot adds.
    public static bool Supports(string aircraft) => Simulation.ExtraAircraft.For(aircraft) is not null;
    // Both pilots' sticks count: A350Keys gives each aircraft the sum.
    public static bool HasSticks(string aircraft) => Simulation.ExtraAircraft.For(aircraft)?.Sticks is not null;

    public static void Start()
    {
        if (!Available) return;
        try
        {
            // Already running (started by hand): leave it.
            if (Running) return;
            _proc = Process.Start(new ProcessStartInfo(ExePath, $"a350 --parent {Environment.ProcessId}")
            {
                WorkingDirectory = Dir, UseShellExecute = false, CreateNoWindow = true,
            });
        }
        catch (Exception e) { Log.Warning("[A350] Could not start A350Keys: {Message}", e.Message); }
    }

    // By its own lock, not by the program's name: the Fenix mode is the same program.
    public static bool Running
    {
        get { if (!Mutex.TryOpenExisting("A350Keys.single", out var m)) return false; m.Dispose(); return true; }
    }

    public static void Stop()
    {
        try { if (_proc is { HasExited: false }) _proc.Kill(); } catch { }
        _proc = null;
    }

    // ---- settings, the same keys A350Keys uses ----
    public static bool Typing { get => Flag("Typing", true); set => Save("Typing", value); }
    public static bool DualInput { get => Flag("DualInput", true); set => Save("DualInput", value); }
    // AUTO (follow the tablet's preferred seat), CPT or FO.
    public static string Seat
    {
        get => (Get("Seat") ?? "AUTO").ToUpperInvariant() switch { "CPT" or "C" => "CPT", "FO" or "F" => "FO", _ => "AUTO" };
        set => Save("Seat", value);
    }
    public static double TakeoverHold
    {
        get => double.TryParse(Get("TakeoverHold"), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && v > 0 ? v : 1.0;
        set => Save("TakeoverHold", value.ToString("0.#", CultureInfo.InvariantCulture));
    }
    public static bool DrawSticks { get => Flag("DrawSticks", true); set => Save("DrawSticks", value); }
    public static bool Callouts { get => Flag("Callouts", true); set => Save("Callouts", value); }

    public static string Summary(Simulation.ExtraAircraft? aircraft)
    {
        if (aircraft is { Typing: null, Sticks: null }) return "Options";
        if (!Available) return "FsCopilotExtras.exe is not next to FsCopilot.exe: typing and flying together are off.";
        var parts = new List<string>();
        if (aircraft is not { Typing: null }) parts.Add($"typing {OnOff(Typing)}");
        if (aircraft is not { Sticks: null }) parts.Add($"flying together {OnOff(DualInput)}");
        return "Options: " + string.Join(" · ", parts);
    }

    static string OnOff(bool b) => b ? "on" : "off";
    static bool Flag(string k, bool def) => Get(k) is { } s ? s.Trim().ToUpperInvariant() is "ON" or "1" or "TRUE" or "YES" : def;
    static void Save(string k, bool v) => Save(k, v ? "ON" : "OFF");

    static readonly object Gate = new();
    static string? Get(string key)
    {
        lock (Gate)
        {
            if (!File.Exists(IniPath)) return null;
            return File.ReadAllLines(IniPath).Select(l => l.Trim())
                .Where(l => !l.StartsWith('#') && l.StartsWith(key + "=", StringComparison.OrdinalIgnoreCase))
                .Select(l => l.Split('=', 2)[1].Trim()).LastOrDefault();
        }
    }
    static void Save(string key, string value)
    {
        lock (Gate)
        {
            var lines = File.Exists(IniPath)
                ? File.ReadAllLines(IniPath).Where(l => !l.Trim().StartsWith(key + "=", StringComparison.OrdinalIgnoreCase)).ToList()
                : new List<string> { "# A350Keys settings, changed from FS Copilot's A350 window; used straight away." };
            lines.Add($"{key}={value}");
            File.WriteAllLines(IniPath, lines);
        }
        Changed?.Invoke();
    }
}

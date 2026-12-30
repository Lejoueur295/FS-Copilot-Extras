// Which aircraft is loaded, and what its file in Extras\ says. Keys and controls are shared only for an aircraft
// that has one: others use some of the same variable names (preferred seat, sidestick drawing, priority lights).
using FsCopilot.Simulation;
using System.Runtime.InteropServices;

namespace A350Keys;

static unsafe class Aircraft
{
    const string D = "SimConnect.dll";
    [DllImport(D, CharSet = CharSet.Ansi)] static extern int SimConnect_Open(out IntPtr h, string name, IntPtr w, uint m, IntPtr e, uint c);
    [DllImport(D)] static extern int SimConnect_Close(IntPtr h);
    [DllImport(D)] static extern int SimConnect_GetNextDispatch(IntPtr h, out IntPtr data, out uint size);
    [DllImport(D, CharSet = CharSet.Ansi)] static extern int SimConnect_RequestSystemState(IntPtr h, uint req, string state);

    const long AskMs = 2000;
    static volatile ExtraAircraft? _now;
    static volatile string _folder = "";
    // The loaded aircraft's folder, empty when not known.
    public static string Folder => _folder;
    // Null until the simulator has said that an aircraft with a file is loaded.
    public static ExtraAircraft? Now => _now;
    public static ExtraSticks? Sticks => _now?.Sticks;
    public static ExtraTyping? Typing => _now?.Typing;
    // Typed keys go through the mailbox (RealSim), not in order with the clicks on the displays.
    public static bool Mailbox => Typing is { WithClicks: false };

    public static void Watch() => new Thread(Loop) { IsBackground = true, Name = "aircraft" }.Start();

    // The public version (dotnet publish -p:Public=true) leaves the A380 alone until its port is tested.
#if PUBLIC
    static ExtraAircraft? Find(string path) => path.Contains("inibuilds-a380", StringComparison.OrdinalIgnoreCase) ? null : ExtraAircraft.For(path);
#else
    static ExtraAircraft? Find(string path) => ExtraAircraft.For(path);
#endif

    // The aircraft's folder, as FS Copilot reads it, so both programs pick the same file.
    static string FolderOf(string path)
    {
        var m = System.Text.RegularExpressions.Regex.Match(path, @"SimObjects\\Airplanes\\([^\\]+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        return m.Success ? m.Groups[1].Value : path;
    }

    static void Loop()
    {
        string last = "";
        while (true)
        {
            IntPtr h = IntPtr.Zero;
            try
            {
                if (SimConnect_Open(out h, "A350 Keys aircraft", IntPtr.Zero, 0, IntPtr.Zero, 0) == 0)
                {
                    long asked = 0; bool open = true;
                    while (open)
                    {
                        long now = Environment.TickCount64;
                        if (now - asked >= AskMs) { asked = now; if (SimConnect_RequestSystemState(h, 1, "AircraftLoaded") != 0) break; }
                        // Its file can be saved at any time.
                        if (last.Length > 0 && Find(_folder) is var again && again != _now) { _now = again; Say(last); }
                        if (SimConnect_GetNextDispatch(h, out var p, out _) != 0) { Thread.Sleep(50); continue; }
                        uint id = ((uint*)p)[2];
                        if (id == 3) open = false;                        // simulator quit
                        if (id != 15) continue;                           // system state: the aircraft's file
                        var path = Marshal.PtrToStringAnsi((IntPtr)((byte*)p + 24)) ?? "";
                        if (path.Length == 0 || path == last) continue;   // empty while loading: keep what is known
                        last = path; _folder = FolderOf(path); _now = Find(_folder); Say(path);
                    }
                    void Say(string path)
                    {
                        var found = _now;
                        App.Log(found == null ? $"aircraft: no file in Extras for it, keys and dual input stay off ({path})"
                            : $"aircraft: {found.Name}, from {found.Source}: dual input {(found.Sticks == null ? "no" : "yes")}, typing {(found.Typing == null ? "no" : "yes")} ({path})");
                    }
                }
            }
            catch (Exception e) { App.Log("aircraft check: " + e.Message); }
            if (h != IntPtr.Zero) SimConnect_Close(h);
            _now = null; _folder = ""; last = "";
            Thread.Sleep(3000);
        }
    }
}

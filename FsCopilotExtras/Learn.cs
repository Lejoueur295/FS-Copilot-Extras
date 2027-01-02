namespace FsCopilotExtras;

using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using FsCopilot.Simulation;
using Microsoft.Win32;

/// <summary>
/// learn "aircraft folder" [...] [--try]: the draft of "draft", completed in the simulator with the aircraft loaded. You click every switch
/// once, and what changes is taken in. With --try it first works every up/down switch by itself, to see which number turns it up.
/// </summary>
static class Learn
{
    const string D = "SimConnect.dll";
    [DllImport(D, CharSet = CharSet.Ansi)] static extern int SimConnect_Open(out IntPtr h, string name, IntPtr w, uint m, IntPtr e, uint c);
    [DllImport(D)] static extern int SimConnect_Close(IntPtr h);
    [DllImport(D)] static extern int SimConnect_GetNextDispatch(IntPtr h, out IntPtr data, out uint size);
    [DllImport(D, CharSet = CharSet.Ansi)] static extern int SimConnect_AddToDataDefinition(IntPtr h, uint def, string name, string unit, uint type, float eps, uint id);
    [DllImport(D)] static extern int SimConnect_RequestDataOnSimObject(IntPtr h, uint req, uint def, uint obj, uint period, uint flags, uint origin, uint interval, uint limit);
    [DllImport(D)] static extern int SimConnect_SetDataOnSimObject(IntPtr h, uint def, uint obj, uint flags, uint count, uint size, ref double v);
    [DllImport(D, CharSet = CharSet.Ansi)] static extern int SimConnect_MapClientEventToSimEvent(IntPtr h, uint ev, string name);
    [DllImport(D)] static extern int SimConnect_TransmitClientEvent(IntPtr h, uint obj, uint ev, uint data, uint group, uint flags);
    [DllImport(D)] static extern int SimConnect_EnumerateInputEvents(IntPtr h, uint req);
    [DllImport(D)] static extern int SimConnect_SubscribeInputEvent(IntPtr h, ulong hash);
    [DllImport(D, CharSet = CharSet.Ansi)] static extern int SimConnect_MapClientDataNameToID(IntPtr h, string name, uint id);
    [DllImport(D)] static extern int SimConnect_AddToClientDataDefinition(IntPtr h, uint def, uint offset, uint size, float eps, uint datum);
    [DllImport(D)] static extern int SimConnect_RequestClientData(IntPtr h, uint data, uint req, uint def, uint period, uint flags, uint origin, uint interval, uint limit);
    [DllImport(D)] static extern int SimConnect_SetClientData(IntPtr h, uint data, uint def, uint flags, uint reserved, uint size, ref uint v);

    const uint Exception = 1, Quit = 3, ObjectData = 8, ClientData = 16, InputEvents = 34, InputEvent = 36;     // what a message is
    const uint StateDef = 1, AskId = 1, PageId = 2, EventsReq = 3, FirstSend = 100, FirstBlock = 10_000;
    const int InBlock = 200, EndOfHeader = 40;

    static IntPtr _h;
    static bool _gone;
    static int _refused;
    static readonly List<string> Names = [];
    static readonly Dictionary<string, double> Now = new(StringComparer.OrdinalIgnoreCase);
    static readonly Dictionary<ulong, string> Events = [];
    static readonly Dictionary<string, uint> Sends = new(StringComparer.OrdinalIgnoreCase);
    static readonly double[] State = [double.NaN, double.NaN, double.NaN];
    static readonly System.Diagnostics.Stopwatch Clock = System.Diagnostics.Stopwatch.StartNew();
    static Action<string, double>? _changed;
    static byte[]? _page;

    public static ProfileDraft? Run(string[] folders, bool tryIt)
    {
        var draft = ProfileDraft.Read(folders, SimulatorFolder());
        if (SimConnect_Open(out _h, "FS Copilot learn", IntPtr.Zero, 0, IntPtr.Zero, 0) != 0)
        {
            Console.WriteLine("The simulator isn't running. Start it, load the aircraft, and try again.");
            return null;
        }
        try { return Session(draft, folders, tryIt) ? draft : null; }
        finally { SimConnect_Close(_h); }
    }

    static bool Session(ProfileDraft draft, string[] folders, bool tryIt)
    {
        SimConnect_AddToDataDefinition(_h, StateDef, "SIM ON GROUND", "Bool", 4, 0, uint.MaxValue);
        SimConnect_AddToDataDefinition(_h, StateDef, "GROUND VELOCITY", "Knots", 4, 0, uint.MaxValue);
        SimConnect_AddToDataDefinition(_h, StateDef, "GENERAL ENG COMBUSTION:1", "Bool", 4, 0, uint.MaxValue);
        SimConnect_RequestDataOnSimObject(_h, StateDef, StateDef, 0, 4, 0, 0, 0, 0);
        SimConnect_EnumerateInputEvents(_h, EventsReq);
        SimConnect_SubscribeInputEvent(_h, 0);      // 0: all of them
        Wait(2);
        if (_gone) return false;

        var all = Listed();
        var complete = all.Count > 0;
        all.UnionWith(InFiles(folders));
        all.UnionWith(draft.Mentioned.Concat(draft.Moving.Keys).Concat(draft.Controls.Select(c => c.Get)).Where(n => n.StartsWith("L:", StringComparison.OrdinalIgnoreCase)));
        Names.AddRange(all.Where(n => n.Length is > 2 and < 250 && !n.Contains(',')));
        for (var i = 0; i < Names.Count; i++) SimConnect_AddToDataDefinition(_h, FirstBlock + (uint)(i / InBlock), Names[i], "Number", 4, 0, (uint)i);
        // Only what changed, each with its number, on every frame.
        for (uint b = 0; b * InBlock < Names.Count; b++) SimConnect_RequestDataOnSimObject(_h, FirstBlock + b, FirstBlock + b, 0, 3, 3, 0, 0, 0);
        Wait(2);
        if (_gone) return false;
        Console.WriteLine($"{Names.Count} variables and {Events.Count} input events to watch{(complete ? "" : ", by the names in the aircraft's files only. For all of them, as in the Behaviors window of the developer mode, put the folder fscopilot-names in Community and restart the simulator")}.");
        if (_refused > 0) Console.WriteLine($"The simulator refused {_refused} requests.");

        if (tryIt && !Directions(draft)) return false;

        var watch = new CockpitWatch(draft.Has);
        void Changed(string name, double value) { if (watch.Change(name, value, Clock.Elapsed.TotalSeconds) && value is var v) Console.WriteLine($"  new: {name} = {v:0.###}"); }
        foreach (var (name, value) in Now) watch.Change(name, value, 0);
        _changed = Changed;
        Console.WriteLine("Hands off for 15 seconds: what moves by itself is no switch.");
        Wait(15);
        watch.Start();
        Console.WriteLine("Now click every switch, knob and breaker once, with a second between them. Press Enter here when you are done.");
        if (Console.IsInputRedirected) { var line = Task.Run(Console.ReadLine); while (!line.IsCompleted && !_gone) Wait(0.05); }
        else while (!_gone && !(Console.KeyAvailable && Console.ReadKey(true).Key == ConsoleKey.Enter)) Wait(0.05);
        _changed = null;
        draft.Learn(watch, Events.Values.Select(e => "B:" + e));
        Console.WriteLine($"{watch.Clicks.Count} clicks seen.");
        return true;
    }

    // ---- which number turns it up ------------------------------------------------------------------

    // A fire handle or an evacuation switch can't always be put back.
    static readonly Regex NotThese = new("FIRE|EVAC|SLIDE|DITCH|EJECT|JETTISON|EXTING|BOTTLE|OXY|DEPLOY", RegexOptions.IgnoreCase);

    static bool Directions(ProfileDraft draft)
    {
        if (State[0] != 1 || !(State[1] < 1) || State[2] != 0)
        {
            Console.WriteLine("--try works the switches by itself. Only parked, on the ground, with the engines off.");
            return false;
        }
        var some = draft.Controls.Where(c => c.Way == ProfileDraft.How.Steps && ProfileDraft.Numbers(c) is not null).ToArray();
        var skipped = some.Where(c => NotThese.IsMatch(c.Id + c.Get + c.Tip)).ToArray();
        some = [.. some.Except(skipped)];
        Console.WriteLine($"Trying {some.Length} switches, each there and back. It takes up to {Math.Max(1, some.Length * 2 / 60)} minutes. Don't touch the cockpit. Any key stops it.");
        int found = 0, turned = 0; var away = new List<string>();
        foreach (var c in some)
        {
            if (_gone) return false;
            if (!Console.IsInputRedirected && Console.KeyAvailable) { Console.ReadKey(true); Console.WriteLine("Stopped."); break; }
            if (State[0] != 1 || !(State[1] < 1)) { Console.WriteLine("The aircraft moves: stopped."); break; }
            var n = ProfileDraft.Numbers(c)!.Value;
            if (!Now.ContainsKey(c.Get)) continue;
            double Position() => Now.GetValueOrDefault(c.Get);
            double? Send(double number)
            {
                double before = Position(); double? moved = null;
                Out(n.To, number);
                for (var end = Clock.Elapsed.TotalSeconds + 0.6; Clock.Elapsed.TotalSeconds < end && !_gone; Wait(0.02))
                    if (!Position().Equals(before)) { moved ??= Position(); if (Clock.Elapsed.TotalSeconds < end - 0.3) end = Clock.Elapsed.TotalSeconds + 0.3; }
                return moved;
            }
            if (CockpitWatch.Direction(n.Up, n.Down, Position, Send) is not { } way) continue;
            found++;
            if (way.Up != n.Up) turned++;
            if (!way.Back) away.Add(c.Get);
            draft.Tried(c, way.Up, way.Down);
        }
        Console.WriteLine($"{found} of {some.Length} moved: {found - turned} were right, {turned} were the other way round and are turned. The rest still says CHECK.");
        if (skipped.Length > 0) Console.WriteLine($"Left alone: {skipped.Length} (fire, oxygen, evacuation and the like).");
        if (away.Count > 0) Console.WriteLine("Not back where they were: " + string.Join(", ", away));
        return true;
    }

    static void Out(string to, double number)
    {
        if (!Sends.TryGetValue(to, out var id))
        {
            Sends[to] = id = FirstSend + (uint)Sends.Count;
            if (to.StartsWith("K:", StringComparison.OrdinalIgnoreCase)) SimConnect_MapClientEventToSimEvent(_h, id, to[2..]);
            else SimConnect_AddToDataDefinition(_h, id, to, "Number", 4, 0, uint.MaxValue);
        }
        if (to.StartsWith("K:", StringComparison.OrdinalIgnoreCase)) SimConnect_TransmitClientEvent(_h, 0, id, unchecked((uint)(int)number), 1, 16);
        else SimConnect_SetDataOnSimObject(_h, id, 0, 0, 0, 8, ref number);
    }

    // ---- the names -----------------------------------------------------------------------------------

    // From the small module, when it is in Community: every L: variable there is.
    static HashSet<string> Listed()
    {
        var all = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        SimConnect_MapClientDataNameToID(_h, "FSC_NAMES_ASK", AskId);
        SimConnect_AddToClientDataDefinition(_h, AskId, 0, 4, 0, uint.MaxValue);
        SimConnect_MapClientDataNameToID(_h, "FSC_NAMES", PageId);
        SimConnect_AddToClientDataDefinition(_h, PageId, 0, 8192, 0, uint.MaxValue);
        SimConnect_RequestClientData(_h, PageId, PageId, PageId, 3, 0, 0, 0, 0);      // 3: every time it is written
        for (uint from = 0; ;)
        {
            _page = null;
            SimConnect_SetClientData(_h, AskId, AskId, 0, 0, 4, ref from);
            for (var i = 0; i < 60 && (_page is null || BitConverter.ToUInt32(_page, 0) != from) && !_gone; i++) Wait(0.05);
            if (_page is null || BitConverter.ToUInt32(_page, 0) != from) break;
            foreach (var n in Encoding.ASCII.GetString(_page, 8, _page.Length - 8).Split('\0', StringSplitOptions.RemoveEmptyEntries)) all.Add("L:" + n);
            var next = BitConverter.ToUInt32(_page, 4);
            if (next <= from) break;
            from = next;
        }
        _refused = 0;       // without the module the simulator says no to all of this
        return all;
    }

    static readonly Regex Written = new(@"\bL:([A-Za-z][\w.\- ]*\w(?::\d+)?)", RegexOptions.Compiled);
    static IEnumerable<string> InFiles(string[] folders) => folders
        .SelectMany(f => Directory.EnumerateFiles(f, "*.*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }))
        .Where(f => Path.GetExtension(f).ToLowerInvariant() is ".xml" or ".js" or ".html" && new FileInfo(f).Length < 60_000_000)
        .SelectMany(f => { try { return Written.Matches(File.ReadAllText(f)).Select(m => "L:" + m.Groups[1].Value).Distinct().ToArray(); } catch (IOException) { return []; } });

    /// <summary>The building blocks that come with the simulator: most cockpits use them. Null when they aren't found.</summary>
    internal static string? SimulatorFolder()
    {
        const string blocks = "fs-base-aircraft-common";
        IEnumerable<string> Steam()
        {
            if (Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) is not string steam) yield break;
            yield return steam;
            var list = Path.Combine(steam, "steamapps", "libraryfolders.vdf");
            if (File.Exists(list)) foreach (Match m in Regex.Matches(File.ReadAllText(list), "\"path\"\\s*\"([^\"]+)\"")) yield return m.Groups[1].Value.Replace(@"\\", @"\");
        }
        IEnumerable<string> Places()
        {
            foreach (var s in Steam()) yield return Path.Combine(s, "steamapps", "common", "MSFS2024", "Packages", blocks);
            foreach (var drive in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed)) yield return Path.Combine(drive.Name, "XboxGames", "Microsoft Flight Simulator 2024", "Content", "Packages", blocks);
            // MSFS 2020, and packages the user put elsewhere.
            foreach (var cfg in new[] { (Environment.SpecialFolder.ApplicationData, @"Microsoft Flight Simulator 2024\UserCfg.opt"), (Environment.SpecialFolder.ApplicationData, @"Microsoft Flight Simulator\UserCfg.opt"),
                         (Environment.SpecialFolder.LocalApplicationData, @"Packages\Microsoft.FlightSimulator_8wekyb3d8bbwe\LocalCache\UserCfg.opt"), (Environment.SpecialFolder.LocalApplicationData, @"Packages\Microsoft.Limitless_8wekyb3d8bbwe\LocalCache\UserCfg.opt") })
            {
                var file = Path.Combine(Environment.GetFolderPath(cfg.Item1), cfg.Item2);
                if (!File.Exists(file) || Regex.Match(File.ReadAllText(file), "InstalledPackagesPath\\s+\"([^\"]+)\"") is not { Success: true } m) continue;
                foreach (var shop in new[] { "Steam", "OneStore" }) yield return Path.Combine(m.Groups[1].Value, "Official", shop, blocks);
            }
            foreach (var sdk in new[] { Environment.GetEnvironmentVariable("MSFS2024_SDK"), Environment.GetEnvironmentVariable("MSFS_SDK"), @"C:\MSFS 2024 SDK" }) if (!string.IsNullOrEmpty(sdk)) yield return Path.Combine(sdk, "ModelBehaviorDefs");
        }
        return Places().FirstOrDefault(Directory.Exists);
    }

    // ---- messages ------------------------------------------------------------------------------------

    static void Wait(double seconds)
    {
        for (var end = Clock.Elapsed.TotalSeconds + seconds; !_gone;)
        {
            while (SimConnect_GetNextDispatch(_h, out var p, out _) == 0) Read(p);
            if (Clock.Elapsed.TotalSeconds >= end) return;
            Thread.Sleep(5);
        }
    }

    static void Read(IntPtr p)
    {
        int Int(int at) => Marshal.ReadInt32(p, at);
        switch ((uint)Int(8))
        {
            case Exception: _refused++; break;
            case Quit: _gone = true; Console.WriteLine("The simulator was closed."); break;
            case ClientData when Int(12) == PageId: var page = new byte[8192]; Marshal.Copy(p + EndOfHeader, page, 0, Math.Min(page.Length, Int(0) - EndOfHeader)); _page = page; break;
            case ObjectData when Int(12) == StateDef: for (var i = 0; i < State.Length; i++) State[i] = BitConverter.Int64BitsToDouble(Marshal.ReadInt64(p, EndOfHeader + 8 * i)); break;
            case ObjectData when Int(12) >= FirstBlock:
                for (int i = 0, at = EndOfHeader; i < Int(36) && at + 12 <= Int(0); i++, at += 12)
                    if (Int(at) is var n && n >= 0 && n < Names.Count) Set(Names[n], BitConverter.Int64BitsToDouble(Marshal.ReadInt64(p, at + 4)));
                break;
            case InputEvents when Int(16) > 0:
                // Longer in one version of the simulator than in the other: the name first, the number after its 64 letters.
                var each = (Int(0) - 28) / Int(16);
                for (var i = 0; i < Int(16) && each >= 72; i++) Events[(ulong)Marshal.ReadInt64(p, 28 + i * each + 64)] = Marshal.PtrToStringAnsi(p + 28 + i * each, 64).Split('\0')[0];
                break;
            case InputEvent when Int(20) == 0 && Events.TryGetValue((ulong)Marshal.ReadInt64(p, 12), out var name): Set("B:" + name, BitConverter.Int64BitsToDouble(Marshal.ReadInt64(p, 24))); break;
        }
    }
    static void Set(string name, double value) { Now[name] = value; _changed?.Invoke(name, value); }
}

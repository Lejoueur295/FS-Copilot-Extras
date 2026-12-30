// FenixSync: helper beside FS Copilot for the Fenix A320. See Engine.cs for the rules.
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using FsCopilot.Simulation;

namespace FenixSync;

static class App
{
    static readonly StreamWriter? file = Open();
    static StreamWriter? Open() { try { return new(Path.Combine(AppContext.BaseDirectory, "FenixSync.log"), false) { AutoFlush = true }; } catch (IOException) { return null; } }
    public static void Log(string s) { var l = DateTime.Now.ToString("HH:mm:ss ") + s; lock (Console.Out) { Console.WriteLine(l); file?.WriteLine(l); } }

    internal static int Main(string[] args)
    {
        if (args.Contains("--selftest")) return SelfTest.All(args.SkipWhile(a => a != "--seed").Skip(1).Select(int.Parse).FirstOrDefault(5), args.SkipWhile(a => a != "--only").Skip(1).FirstOrDefault("")); if (args.Contains("--efbtest")) return EfbTest.Run(); if (args.Contains("--otherpc")) return OtherPc.Run();
        using var one = new Mutex(true, "FenixSync.single", out bool first);
        // A helper that only waits to put the options back makes room for a new one.
        using var room = new EventWaitHandle(false, EventResetMode.AutoReset, "FenixSync.room"); room.Reset();
        if (!first) { room.Set(); try { first = one.WaitOne(8000); } catch (AbandonedMutexException) { first = true; } }
        if (!first) { Console.WriteLine("FenixSync is already running."); return 1; }
        try { Console.OutputEncoding = Encoding.UTF8; Console.Title = "FenixSync"; } catch (IOException) { }
        // Started by the FS Copilot app: close with it (the own settings are put back on the way out).
        Action? leave = null; int at = Array.IndexOf(args, "--parent");
        if (at >= 0 && at + 1 < args.Length && int.TryParse(args[at + 1], out var pid))
        {
            System.Diagnostics.Process? app = null; try { app = System.Diagnostics.Process.GetProcessById(pid); } catch (ArgumentException) { return 0; }
            new Thread(() => { app.WaitForExit(); Log("FS Copilot closed"); leave?.Invoke(); Environment.Exit(0); }) { IsBackground = true }.Start();
        }
        bool watch = args.Contains("--watch");
        Log("FenixSync started" + (watch ? " (only watching, changes nothing)" : "") + ". Both pilots need it, next to FS Copilot.");
        ExtraAircraft.Said += Log;
        if (Names.File is null) Log("Extras: no file for the Fenix, nothing is kept the same. It is fenix-a320.yaml in the Extras folder");
        else foreach (var l in Names.All.Lines()) Log(l);
        var inbox = new ConcurrentQueue<Action>(); var sim = new RealSim { ReadOnly = watch }; var fenix = new Fenix { ReadOnly = watch };
        var web = new Web(8093, "http://localhost:8083", Log);
        Engine? engine = null; long Now() => Environment.TickCount64;
        var pipe = new Pipe(sim.Post, m => engine?.OnMessage(m));
        sim.Debug = args.Contains("--debug"); sim.Received = raw => inbox.Enqueue(() => pipe.Receive(raw, Now()));
        void Fresh() => engine = new Engine($"{DateTime.UtcNow.Ticks / TimeSpan.TicksPerSecond:x}-{Random.Shared.Next(0xFFFF):x4}", new Queued(sim, inbox), fenix, pipe.Send, Log, Now, () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) { Efb = web };
        // The SimBrief ID typed by the pilot who makes the session: FenixSync.ini (FS Copilot will fill this
        // file).
        string Beside(string n) => Path.Combine(AppContext.BaseDirectory, n);
        string Ini(string key) { try { return File.ReadLines(Beside("FenixSync.ini")).Select(l => l.Split('=', 2)).FirstOrDefault(x => x.Length == 2 && x[0].Trim().Equals(key, StringComparison.OrdinalIgnoreCase))?[1].Trim() ?? ""; } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return ""; } }
        string SbId() => Ini("SimbriefId"); int Role() => Ini("Role").ToLowerInvariant() switch { "creator" => 1, "guest" => 0, _ => -1 };
        var own = new OwnCopy(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FsCopilotExtras"), Beside("FenixSync-my-settings.json"));
        Options? opt = null; void NewOptions() { if (watch || engine == null) return; var e = engine; opt = e.Opt = new Options(fenix, own.Load, own.Save, SbId, e.SendOptions, Log, Now, e.Id, Role); }
        sim.PowerRead = (p, own) => inbox.Enqueue(() => engine?.Pwr?.Read(p, own));
        sim.BrakeRead = (p, own) => inbox.Enqueue(() => engine?.Brk?.Read(p, own));
        sim.FcuRead = p => inbox.Enqueue(() => engine?.Fcu?.Read(p));
        fenix.Settings = s => inbox.Enqueue(() => { if (engine != null) opt?.Step(s, engine.HasPeer, sim.Master, sim.Ground); });
        // The own options go back before this program ends: through Fenix on the ground, or into its file once
        // it's closed.
        static bool FenixRuns() { var p = System.Diagnostics.Process.GetProcessesByName("Fenix"); foreach (var x in p) x.Dispose(); return p.Length > 0; }
        bool left = false; long gone = -1, looked = 0;
        // Without an aircraft there are no options yet, but some may be left over from last time.
        Options Mine() => opt ??= new Options(fenix, own.Load, own.Save, SbId, (_, _) => { }, Log, Now, "", Role);
        void InFile() => Mine().EndInFile(OwnFile.Default);
        leave = () =>
        {
            if (watch || !Mine().Borrowed) { left = true; return; }
            long since = Now(); inbox.Enqueue(() => Mine().End());
            while (Mine().Borrowed)
            {
                if (room.WaitOne(300)) break;
                if (!FenixRuns())
                {
                    Thread.Sleep(2000); if (FenixRuns()) continue;   // it may still be saving
                    using var done = new ManualResetEventSlim(); inbox.Enqueue(() => { InFile(); done.Set(); }); done.Wait(5000); break;
                }
                // In flight the options stay until the landing, or until the simulator is closed.
                if ((sim.Ground || !sim.Ready) && Now() - since > 30000) break;
            }
            left = true;
        };
        AppDomain.CurrentDomain.ProcessExit += (_, _) => { try { if (!left && !watch && opt is { Borrowed: true } o) { if (FenixRuns()) { o.Restore(sim.Ground, []); fenix.Flush(); } else InFile(); } } catch { } };
        // Something ended badly last time and Fenix isn't running yet: put them back before it starts.
        if (!watch && own.Load() is { Length: > 2 } && !FenixRuns()) InFile();
        // Pedals, toe brakes and tiller of both pilots together, at any speed: the A350's code
        // (..\A350Keys\Dual.cs). Hurfi's sidestick page has the sticks.
        if (!watch && Names.File?.Sticks is { } pedals)
        {
            A350Keys.Settings.Seat = "CPT"; A350Keys.Settings.DrawSticks = false;
            _ = new A350Keys.Dual(() => sim.Ready ? pedals : null, () => sim.Ready ? "fenix" : "", s => { if (!s.Contains("this PC flies")) Log(s.Replace("dual input:", "pedals, brakes, tiller:").Replace("the first officer's", "the other pilot's")); }) { EchoOnce = true };
        }
        web.Key = sim.Typed;
        web.Clicked = (t, j) => inbox.Enqueue(() => engine?.OnClick(t, j)); web.Touched = t => inbox.Enqueue(() => engine?.OnTouch(t));
        var views = new (string, string[], bool)?[3]; web.View = (t, r, x, o) => inbox.Enqueue(() => { views[t] = (r, x, o); engine?.OnView(t, r, x, o); });
        web.Wrote = (n, v) => inbox.Enqueue(() => engine?.OnWrite(n, v)); if (!watch && !args.Contains("--noefb")) web.Start();   // --noefb: tests that must not touch the tablets
        new Thread(() => fenix.Loop(() => sim.Ready, d => inbox.Enqueue(() => { sim.Shown(d); engine?.OnDisplay(1, d[0]); engine?.OnDisplay(2, d[1]); }), f => inbox.Enqueue(() => engine?.OnFields(f)))) { IsBackground = true }.Start();
        // Only the parts the Fenix's file has.
        void NewParts(Engine e)
        {
            if (Names.Has("external_power")) e.NewPower(sim.PressPower, Role);
            if (Names.Has("fcu")) e.NewFcu(sim.Turn, Role);
            if (Names.Has("autobrake")) e.NewBrake(sim.PressBrake, Role, () => sim.Master);
            if (Names.All.HasFlightData) e.NewFms(Role);
        }
        long pumped = 0; bool was = false;
        while (true)
        {
            if (sim.Ready != was) { was = sim.Ready; if (was) { Fresh(); NewOptions(); NewParts(engine!);  sim.Again(engine); for (int i = 0; i < 3; i++) if (views[i] is { } v) engine!.OnView(i, v.Item1, v.Item2, v.Item3); } else { engine = null; Log("waiting for the Fenix A320"); } }
            while (inbox.TryDequeue(out var a)) a();
            if (was) { engine!.Tick(); if (Now() - pumped >= 30) { pumped = Now(); pipe.Pump(); } }
            // Fenix was closed and FS Copilot is still open: don't wait for it to close too. The simulator may
            // still run.
            if (!watch && Now() - looked > 5000)
            {
                looked = Now(); if (!Mine().Borrowed || FenixRuns()) gone = -1; else if (gone < 0) gone = looked; else if (looked - gone > 4000) InFile();
            }
            Thread.Sleep(10);
        }
    }
    // Key presses are noticed on the simulator's thread: hand them to the engine's own.
    sealed class Queued(RealSim s, ConcurrentQueue<Action> inbox) : ISim
    {
        public Action<int, string, int>? LocalKey { set => s.LocalKey = (c, k, h) => inbox.Enqueue(() => value?.Invoke(c, k, h)); }
        public void Press(int cdu, string key, int hold) => s.Press(cdu, key, hold); public void CancelQueued() => s.CancelQueued(); public bool Busy => s.Busy;
    }
}

// Fenix's own service on this PC. Only the names below are ever written.
sealed class Fenix : IFenix, ISettings
{
    readonly HttpClient _h = new() { Timeout = TimeSpan.FromSeconds(10) }; readonly ConcurrentQueue<(string N, string T, string V)> _w = new(); bool _said;
    public bool ReadOnly;
    public void Write(string n, string t, string v) { if (Engine.Fields.Any(f => f.Name == n && f.Type == t) || Fms.Writable(n) == t) _w.Enqueue((n, t, v)); }
    public void Set(string k, string v) { if (Options.Keys.Contains(k)) _s.Enqueue((k, v is "True" or "False" ? v.ToLowerInvariant() : v)); }
    public void Default(string k) { if (Options.Keys.Contains(k)) _s.Enqueue((k, null)); }
    readonly ConcurrentQueue<(string K, string? V)> _s = new();
    public Action<Dictionary<string, Setting>>? Settings;
    public void Flush()
    {
        while (_s.TryDequeue(out var x)) if (!ReadOnly)
        {
            var r = x.V == null ? Ask(new { query = "mutation D($k: String!) { settings { setDefault(key: $k) { success } } }", variables = new { k = x.K } }) : Ask(new { query = "mutation S($s: SetSettingInput!) { settings { setSetting(setSetting: $s) { success } } }", variables = new { s = new { key = x.K, value = x.V, persist = false } } });
            if (r.GetAwaiter().GetResult().TryGetProperty("errors", out _)) App.Log($"options: Fenix refused {(x.K == Options.Sb ? "the SimBrief ID" : x.K)}");
        }
    }
    // Everything outside our own list, sign-ins included, is dropped here straight away.
    Dictionary<string, Setting> ReadSettings()
    {
        var o = new Dictionary<string, Setting>();
        foreach (var x in Ask(new { query = "{ settings { state { settings { key value source writable } } } }" }).GetAwaiter().GetResult().GetProperty("data").GetProperty("settings").GetProperty("state").GetProperty("settings").EnumerateArray())
            if (x.GetProperty("key").GetString() is { } k && Options.Keys.Contains(k) && x.GetProperty("writable").GetBoolean()) o[k] = new(x.GetProperty("value").ToString(), x.GetProperty("source").ToString());
        return o;
    }
    async Task<JsonElement> Ask(object body)
    {
        using var c = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        using var r = await _h.PostAsync("http://127.0.0.1:8083/graphql", c); r.EnsureSuccessStatusCode();
        using var d = JsonDocument.Parse(await r.Content.ReadAsStringAsync()); return d.RootElement.Clone();
    }
    public async Task<Dictionary<string, string?>> Read(IEnumerable<string> names)
    {
        var n = names.ToArray();
        var q = "{ dataRef { " + string.Join(' ', n.Select((x, i) => $"a{i}: dataRef(name:{JsonSerializer.Serialize(x)}){{value}}")) + " } }";
        var d = (await Ask(new { query = q })).GetProperty("data").GetProperty("dataRef"); var o = new Dictionary<string, string?>();
        for (int i = 0; i < n.Length; i++) o[n[i]] = d.TryGetProperty("a" + i, out var v) && v.ValueKind == JsonValueKind.Object && v.GetProperty("value") is { ValueKind: not JsonValueKind.Null } s ? s.ToString() : null;
        return o;
    }
    async Task Put(string n, string t, string v)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture; double.TryParse(v, inv, out var num);
        object val = t switch { "Boolean" => v.Equals("true", StringComparison.OrdinalIgnoreCase), "Int" => (int)Math.Round(num), "Float" => num, _ => v };
        var op = t == "Boolean" ? "writeBool" : "write" + t;
        var r = await Ask(new { query = $"mutation W($name: String!, $value: {t}!) {{ dataRef {{ {op}(name: $name, value: $value) }} }}", variables = new { name = n, value = val } });
        if (r.TryGetProperty("errors", out var e)) App.Log("EFB: Fenix refused a value: " + e.ToString()[..Math.Min(200, e.ToString().Length)]);
    }
    public void Loop(Func<bool> on, Action<string?[]> displays, Action<Dictionary<string, string?>> fields)
    {
        long f = 0, o = 0; var names = Engine.Fields.Select(x => x.Name).Concat(Names.All.HasFlightData ? Fms.Names : []).ToArray();
        while (true)
        {
            Thread.Sleep(150);
            if (!on()) { f = 0; _w.Clear(); _s.Clear(); continue; }
            try
            {
                while (_w.TryDequeue(out var w)) if (!ReadOnly) Put(w.N, w.T, w.V).GetAwaiter().GetResult();
                if (Names.All.McduDisplay != "") { var d = Read([Names.Display(1), Names.Display(2)]).GetAwaiter().GetResult(); displays([.. d.Values]); }
                if (Environment.TickCount64 - f > 1500) { f = Environment.TickCount64; if (names.Length > 0) fields(Read(names).GetAwaiter().GetResult()); }
                Flush(); if (Settings != null && Environment.TickCount64 - o > 3000) { o = Environment.TickCount64; Settings(ReadSettings()); }
                if (_said) { _said = false; App.Log("Fenix answers again"); }
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException or InvalidOperationException)
            { if (!_said) { _said = true; App.Log("Fenix does not answer: " + e.Message); } Thread.Sleep(2000); }
        }
    }
}

// All SimConnect calls happen on one thread.
sealed unsafe class RealSim : ISim
{
    const string D = "SimConnect.dll";
    [DllImport(D, CharSet = CharSet.Ansi)] static extern int SimConnect_Open(out IntPtr h, string name, IntPtr w, uint m, IntPtr e, uint c);
    [DllImport(D)] static extern int SimConnect_Close(IntPtr h);
    [DllImport(D, CharSet = CharSet.Ansi)] static extern int SimConnect_AddToDataDefinition(IntPtr h, uint def, string name, string unit, uint type, float eps, uint id);
    [DllImport(D)] static extern int SimConnect_RequestDataOnSimObject(IntPtr h, uint req, uint def, uint obj, uint period, uint flags, uint origin, uint interval, uint limit);
    [DllImport(D)] static extern int SimConnect_SetDataOnSimObject(IntPtr h, uint def, uint obj, uint flags, uint count, uint size, ref double v);
    [DllImport(D)] static extern int SimConnect_GetNextDispatch(IntPtr h, out IntPtr data, out uint size);
    [DllImport(D, CharSet = CharSet.Ansi)] static extern int SimConnect_RequestSystemState(IntPtr h, uint req, string state);
    [DllImport(D, CharSet = CharSet.Ansi)] static extern int SimConnect_MapClientDataNameToID(IntPtr h, string name, uint id);
    [DllImport(D)] static extern int SimConnect_CreateClientData(IntPtr h, uint id, uint size, uint flags);
    [DllImport(D)] static extern int SimConnect_AddToClientDataDefinition(IntPtr h, uint def, uint offset, uint size, float eps, uint datum);
    [DllImport(D)] static extern int SimConnect_RequestClientData(IntPtr h, uint id, uint req, uint def, uint period, uint flags, uint origin, uint interval, uint limit);
    [DllImport(D)] static extern int SimConnect_SetClientData(IntPtr h, uint id, uint def, uint flags, uint reserved, uint size, byte[] data);

    public static readonly string[] Keys = [.. Names.All.McduKeys];
    readonly ConcurrentQueue<(int Var, int Hold, string Rule)> _jobs = new(); readonly ConcurrentQueue<string> _out = new(); volatile bool _busy, _ready;
    public bool ReadOnly, Debug, Other /* test only: plays the other PC on this one */; public bool Ready => _ready; volatile bool _held; /* the pilot holds a key right now: no correction may start */ public bool Busy => _busy || _held || !_jobs.IsEmpty; public Action<string>? Received; public Action<int, string, int>? LocalKey { get; set; }
    public RealSim() => new Thread(Loop) { IsBackground = true, Name = "sim" }.Start();
    public void Press(int cdu, string spec, int hold) { var (key, rule) = KeyRule.Split(spec); int k = Array.IndexOf(Keys, key); if (Other) { App.Log($"would press {key} on MCDU {cdu}"); return; } if (k >= 0 && cdu is 1 or 2 && !ReadOnly) _jobs.Enqueue(((cdu - 1) * Keys.Length + k, Math.Clamp(hold, 60, 3000), rule)); }
    public void CancelQueued() => _jobs.Clear();
    // A key pressed on Fenix's web page.
    public void Typed(int cdu, string key) { if (Array.IndexOf(Keys, key) >= 0) LocalKey?.Invoke(cdu, key, 100); }
    // Fenix needs about a quarter of a second to open a page and drops a key pressed before that.
    readonly PageWait _page = new(); static bool Opens(string k) => k.StartsWith("LSK") || k.StartsWith("ARROW") || Names.All.McduPageKeys.Contains(k);
    // What the two MCDUs show now, each time they are read.
    public void Shown(string?[] d) { for (int i = 0; i < 2 && i < d.Length; i++) _page.Shown(i, d[i]); }
    // External power: every change of the button or its lights, and whether this program clicked it.
    public Action<PowerNow, bool>? PowerRead; volatile bool _power;
    // Autobrake: every change of its lights or buttons, and whether this program clicked one.
    public Action<BrakeNow, bool>? BrakeRead; volatile int _brake; volatile object? _lastBrake; static readonly string[] BrakeKeys = ["LO", "MED", "MAX"]; static string BrakeName(string k, string what) => "L:" + Names.V($"autobrake.{k.ToLowerInvariant()}.{what}");
    public void PressBrake(int button) { if (Other) App.Log($"would press autobrake {BrakeKeys[button - 1]}"); else if (!ReadOnly) _brake = button; }
    // The first reading comes before there is an engine to take it. Without it, the pilot's first click would be
    // the starting point.
    volatile object? _lastPower; volatile FcuNow? _lastFcu; PowerNow LastPower { set => _lastPower = value; } FcuNow LastFcu { get => _lastFcu!; set => _lastFcu = value; }
    public void Again(Engine e) { if (_lastPower is PowerNow p) e.Pwr?.Read(p, true); if (_lastFcu is { } f) e.Fcu?.Read(f); if (_lastBrake is BrakeNow b) e.Brk?.Read(b, true); }
    public Action<FcuNow>? FcuRead; volatile FcuHands? _hands;
    public void Turn(int control, int d) { if (Other) App.Log($"would turn {Fcu.Controls[control].Var} {d:+0;-0}"); else if (!ReadOnly) _hands?.Add(control, d); }
    public void PressPower() { if (!ReadOnly && !Other) _power = true; }
    public void Post(string s) { if (!ReadOnly && Encoding.ASCII.GetByteCount(s) < 511) _out.Enqueue(s); }

    volatile bool _master, _ground; public bool Master => _master; public bool Ground => _ground;
    void Loop()
    {
        while (true)
        {
            IntPtr h = IntPtr.Zero;
            try { if (SimConnect_Open(out h, "FenixSync", IntPtr.Zero, 0, IntPtr.Zero, 0) == 0) Session(h); }
            catch (Exception e) { App.Log("simulator link error: " + e.Message); }
            if (h != IntPtr.Zero) SimConnect_Close(h);
            _ready = _busy = _held = _power = false; _brake = 0; _lastPower = null; _lastBrake = null; _lastFcu = null; _jobs.Clear(); _out.Clear(); Thread.Sleep(3000);
        }
    }
    void Session(IntPtr h)
    {
        int n = 2 * Keys.Length;
        for (int i = 0; i < n; i++)
        {
            var v = Names.Key(i / Keys.Length + 1, Keys[i % Keys.Length]);
            SimConnect_AddToDataDefinition(h, 1, v, "Number", 4, 0, uint.MaxValue); SimConnect_AddToDataDefinition(h, (uint)(100 + i), v, "Number", 4, 0, uint.MaxValue);
        }
        SimConnect_AddToDataDefinition(h, 1, "L:FSC_CONTROL", "Number", 4, 0, uint.MaxValue); SimConnect_AddToDataDefinition(h, 1, "SIM ON GROUND", "Bool", 4, 0, uint.MaxValue);
        // External power comes after the MCDU keys: number n for the click, then its lights and the lamp test
        // switch.
        foreach (var v in new[] { "button", "on", "available", "lamp_test" }.Select(x => Names.V("external_power." + x))) SimConnect_AddToDataDefinition(h, 1, "L:" + v, "Number", 4, 0, uint.MaxValue);
        SimConnect_AddToDataDefinition(h, (uint)(100 + n), "L:" + Names.V("external_power.button"), "Number", 4, 0, uint.MaxValue);
        // The FCU: counts, numbers and lights, in the order of Fcu.cs.
        int fc = n + 6, fn = fc + Fcu.Controls.Length, ff = fn + Fcu.Nums.Length;
        foreach (var v in Fcu.Controls.Select(c => c.Var).Concat(Fcu.Nums).Concat(Fcu.Flags)) SimConnect_AddToDataDefinition(h, 1, "L:" + v, "Number", 4, 0, uint.MaxValue);
        for (int i = 0; i < Fcu.Controls.Length; i++) SimConnect_AddToDataDefinition(h, (uint)(400 + i), "L:" + Fcu.Controls[i].Var, "Number", 4, 0, uint.MaxValue);
        // The autobrake: its three buttons, their ON lights and the speed.
        int fb = ff + Fcu.Flags.Length;
        foreach (var v in BrakeKeys.Select(k => BrakeName(k, "button")).Concat(BrakeKeys.Select(k => BrakeName(k, "on"))).Append("GROUND VELOCITY")) SimConnect_AddToDataDefinition(h, 1, v, v[0] == 'G' ? "Knots" : "Number", 4, 0, uint.MaxValue);
        for (int i = 0; i < 3; i++) SimConnect_AddToDataDefinition(h, (uint)(450 + i), BrakeName(BrakeKeys[i], "button"), "Number", 4, 0, uint.MaxValue);
        BrakeNow? brake = null; var count = new double[3]; KeyPress? foot = null; int which = 0; long footAt = 0;
        var hands = _hands = new FcuHands((i, v) => SimConnect_SetDataOnSimObject(h, (uint)(400 + i), 0, 0, 0, 8, ref v)); FcuNow? fcu = null;
        foreach (var (name, id) in new[] { (Other ? "FSC_BUS_IN" : "FSC_BUS_OUT", 1u), (Other ? "FSC_BUS_OUT" : "FSC_BUS_IN", 2u) })
        { SimConnect_MapClientDataNameToID(h, name, id); SimConnect_CreateClientData(h, id, 512, 0); SimConnect_AddToClientDataDefinition(h, id, 0, 512, 0, uint.MaxValue); }
        SimConnect_RequestClientData(h, 2, 2, 2, 3, 0, 0, 0, 0);
        var keys = new KeyClicks(n, Keys.Length); var own = new bool[n]; bool have = false, fenix = false, asked = false;
        (int Var, KeyPress Press)? cur = null; int frame = 0; PowerNow? power = null; KeyPress? click = null; long clicked = 0; long alive = Environment.TickCount64, state = 0, wait = 0;
        void Set(int i, double v) => SimConnect_SetDataOnSimObject(h, (uint)(100 + i), 0, 0, 0, 8, ref v);
        while (true)
        {
            long now = Environment.TickCount64;
            if (now - state > 2000) { state = now; if (SimConnect_RequestSystemState(h, 3, "AircraftLoaded") != 0) return; }
            if (fenix && !asked) { asked = true; keys = new KeyClicks(n, Keys.Length); have = false; alive = now; SimConnect_RequestDataOnSimObject(h, 1, 1, 0, 3, 0, 0, 0, 0); }
            // A reloaded flight can leave this link open but silent: connect again. A paused simulator is silent
            // too: a new link that has had no data yet simply waits for it.
            if (asked && now - alive > (have ? 4000 : 30000)) { if (_ready) App.Log("no data from the simulator, connecting again"); return; }
            if (SimConnect_GetNextDispatch(h, out var p, out _) == 0)
            {
                uint id = ((uint*)p)[2];
                if (id == 3) return;
                if (id == 1) App.Log($"simulator rejected a request (code {((uint*)p)[3]})");
                if (id == 15)
                {
                    var path = Marshal.PtrToStringAnsi((IntPtr)((byte*)p + 24)) ?? ""; if (path == "") continue;
                    bool f = path.Contains("FNX", StringComparison.OrdinalIgnoreCase) || path.Contains("fenix", StringComparison.OrdinalIgnoreCase);
                    if (f && !fenix) { fenix = true; App.Log("aircraft: Fenix A320"); } else if (!f && fenix) return;
                }
                if (id == 16) Received?.Invoke(Marshal.PtrToStringAnsi((IntPtr)((byte*)p + 40), 512).Split('\0')[0]);
                if (id != 8) continue;
                var d = (double*)((byte*)p + 40); frame++; alive = now; _master = d[n] is 1 or 3; _ground = d[n + 1] > 0.5;
                bool held = false;
                for (int i = 0; i < n; i++)
                {
                    // A key pressed by this program is the other pilot's: sending it back would double it.
                    bool down = keys.Read(i, d[i], own[i], now, (k, ms) =>
                    {
                        if (Other) return;
                        if (Debug) App.Log($"noticed {Keys[k % Keys.Length]} ({ms} ms)");
                        LocalKey?.Invoke(k / Keys.Length + 1, Keys[k % Keys.Length], ms);
                    });
                    if (own[i]) { if (!down && cur?.Var != i) own[i] = false; } else held |= keys.Held(i, now);
                }
                keys.Done();
                var pw = new PowerNow(Math.Round(d[n + 2]), d[n + 3] > 0.5, d[n + 4] > 0.5, d[n + 5] > 1.5);
                if (pw != power) { power = pw; LastPower = pw; PowerRead?.Invoke(pw, click != null || now - clicked < 1500); }
                double[] Part(int from, int count) { var r = new double[count]; for (int i = 0; i < count; i++) r[i] = d[from + i]; return r; }
                var f1 = new FcuNow(Part(fc, Fcu.Controls.Length), Part(fn, Fcu.Nums.Length), [.. Part(ff, Fcu.Flags.Length).Select(x => x > 0.5)]);
                if (fcu == null || !fcu.Same(f1)) { fcu = LastFcu = f1; FcuRead?.Invoke(f1); }
                for (int i = 0; i < 3; i++) count[i] = Math.Round(d[fb + i]);
                var bn = BrakeNow.From(d[fb + 3] > 0.5, d[fb + 4] > 0.5, d[fb + 5] > 0.5, d[n + 5] > 1.5, f1.Flags[0], _ground, d[fb + 6], count[0] + count[1] + count[2]);
                if (bn != brake) { brake = bn; _lastBrake = bn; BrakeRead?.Invoke(bn, foot != null || footAt != 0 && now - footAt < 1500); }
                hands.Step(f1.Counts, frame, now);
                _held = held; have = true; _ready = true;
            }
            else Thread.Sleep(2);
            if (_out.TryDequeue(out var s)) { var b = new byte[512]; Encoding.ASCII.GetBytes(s, b); SimConnect_SetClientData(h, 1, 1, 0, 0, 512, b); }
            if (_power && click == null && power is { } pn) { _power = false; if (!KeyClicks.Down(pn.Clicks)) click = new KeyPress(pn.Clicks, 150, v => Set(n, v)); }
            if (click != null && click.Step(power!.Value.Clicks, frame, now)) { if (click.Failed) App.Log("external power: the aircraft did not take the click"); click = null; clicked = now; }
            if (_brake is > 0 and var b0 && foot == null && brake != null) { _brake = 0; which = b0 - 1; if (!KeyClicks.Down(count[which])) { int w = which; foot = new KeyPress(count[w], 150, v => SimConnect_SetDataOnSimObject(h, (uint)(450 + w), 0, 0, 0, 8, ref v)); } }
            if (foot != null && foot.Step(count[which], frame, now)) { if (foot.Failed) App.Log($"autobrake: the aircraft did not take the click on {BrakeKeys[which]}"); foot = null; footAt = now; }
            // A key that would do something else on the page that is open now is left out, and with it what was to
            // follow on this MCDU.
            if (cur == null && _jobs.TryPeek(out var ask) && ask.Rule != "" && _page.Ready(ask.Var / Keys.Length, now) && !KeyRule.Allows(Keys[ask.Var % Keys.Length], ask.Rule, _page.Text(ask.Var / Keys.Length)))
            {
                int on = ask.Var / Keys.Length; if (ask.Rule != "!") App.Log($"MCDU {on + 1}: {Keys[ask.Var % Keys.Length]} left out, it would do something else here");
                if (ask.Rule == "!") _jobs.TryDequeue(out _); else for (int left = _jobs.Count; left > 0 && _jobs.TryDequeue(out var x); left--) if (x.Var / Keys.Length != on) _jobs.Enqueue(x);
            }
            // The pilot's own finger on the same key goes first (3 seconds at most).
            if (cur != null || !_jobs.TryPeek(out var next) || !have || !KeyClicks.Down(keys.Value(next.Var))) wait = now;
            if (cur == null && have && (wait == now || now - wait > 3000) && (!_jobs.TryPeek(out var peek) || _page.Ready(peek.Var / Keys.Length, now)) && _jobs.TryDequeue(out var j)) { _busy = true; _page.Pressing(j.Var / Keys.Length); own[j.Var] = true; cur = (j.Var, new KeyPress(keys.Value(j.Var), j.Hold, v => Set(j.Var, v))); }
            // Down and up for at least 3 frames each, and each one seen in the count, so that the aircraft can't
            // miss either.
            if (cur is { } c && c.Press.Step(keys.Value(c.Var), frame, now))
            {
                if (c.Press.Failed) App.Log($"MCDU {c.Var / Keys.Length + 1}: the aircraft did not take the key {Keys[c.Var % Keys.Length]}");
                if (Opens(Keys[c.Var % Keys.Length])) _page.Released(c.Var / Keys.Length, now);
                own[c.Var] = false; cur = null; _busy = false;
            }
        }
    }
}

using Settings = FsCopilot.Settings;
using System.Diagnostics;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using FsCopilot.Connection;
using FsCopilot.Network;
using FsCopilot.Simulation;
using Xunit.Abstractions;

// The app's own sharing code on the real A220 in the simulator, with this test as the other pilot. Only with
// FSC_A220=1, an aircraft in level flight with autopilot and autothrust on, and FS Copilot closed.
[Collection("Definitions folder")]
public class A220LiveTests(ITestOutputHelper output)
{
    private sealed class OnePilot : INetwork
    {
        public readonly Subject<object> In = new();
        public readonly List<(string Name, double Value)> Sent = [];
        public readonly BehaviorSubject<ICollection<Peer>> Here = new(Array.Empty<Peer>());
        public IObservable<ICollection<Peer>> Peers => Here;
        public readonly Subject<object> Out = new();
        public IObservable<bool> Connecting { get; init; } = Observable.Never<bool>();
        public IObservable<string> PeerLeft => Observable.Never<string>();
        public Task<ConnectionResult> Connect(string target, CancellationToken ct) => throw new NotSupportedException();
        public void Disconnect() { }
        public void DrainDisconnect(TimeSpan grace) { }
        public void SendAll<TPacket>(TPacket packet, bool unreliable = false) where TPacket : notnull
        {
            Out.OnNext(packet);
            if (packet is not Coordinator.Update u || unreliable) return;
            lock (Sent) Sent.Add((u.Name, Convert.ToDouble(u.Value)));
        }
        public void SendAll<TPacket>(TPacket packet, Delivery delivery) where TPacket : notnull => Out.OnNext(packet);
        public void RegisterPacket<TPacket, TCodec>() where TPacket : notnull where TCodec : IPacketCodec<TPacket>, new() { }
        public IObservable<TPacket> Stream<TPacket>() => In.OfType<TPacket>();
        public void ResetPacketLoss() { }
    }

    // On the ground: the other pilot presses and lets go of every push-button, what it does here, step by step.
    [Fact]
    public void EveryButtonTakesOnePress()
    {
        if (Environment.GetEnvironmentVariable("FSC_A220") != "press") return;
        using var sim = new SimClient("FSC A220 press");
        var net = new OnePilot();
        using var settings = new Settings();
        using var master = new MasterSwitch(sim, net, "me");
        using var panels = new PanelServer();
        using var env = new EnvironmentSync(sim, net);
        var captured = new BehaviorControlOverrideState();
        using var position = new PositionAuthority(sim, net, master, settings, "me", captured, new GsxTug());
        using var app = new Coordinator(sim, net, master, panels, env, position, settings, captured);
        var profile = Definitions.Load(A220Tests.CopyProfile());
        var buttons = profile.Where(d => d.SetText?.TrimEnd('"').EndsWith(": ''") == true && !d.Get.Contains("Fire") && !d.Get.Contains("Erase") && !d.Get.Contains("Door")).ToList();
        var steps = buttons.ToDictionary(d => d.Get, _ => new List<string>());
        var clock = System.Diagnostics.Stopwatch.StartNew(); double from = 0;
        foreach (var d in buttons)
            sim.Stream(d.Get, d.Units).Subscribe(v => { lock (steps) steps[d.Get].Add($"{Convert.ToDouble(v):0.##}@{clock.Elapsed.TotalSeconds - from:0.0}"); });
        app.Load(profile);
        Assert.True(Convert.ToDouble(sim.Stream("A:SIM ON GROUND", "bool").FirstAsync().Timeout(TimeSpan.FromSeconds(8)).Wait()) == 1, "only on the ground");
        Thread.Sleep(3000);
        foreach (var d in buttons)
        {
            string before; lock (steps) { before = steps[d.Get].LastOrDefault() ?? "?"; steps[d.Get].Clear(); }
            lock (net.Sent) net.Sent.Clear();
            from = clock.Elapsed.TotalSeconds;
            net.In.OnNext(new Coordinator.Update(d.Get, 1.0)); Thread.Sleep(200);
            net.In.OnNext(new Coordinator.Update(d.Get, 0.0)); Thread.Sleep(1100);
            string after; lock (steps) after = string.Join(" ", steps[d.Get]);
            string sent; lock (net.Sent) sent = string.Join(" ", net.Sent.Select(s => $"{s.Name}={s.Value:0.##}"));
            output.WriteLine($"{d.Get}: before {before.Split('@')[0]}, then [{after}], sent back [{sent}]");
        }
    }

    // On the ground, engines running: every ordinary control gets the opposite value from the other pilot, through
    // the app's own code, and then its old value again. Nothing that hurts a running aircraft.
    [Fact]
    public void EveryControlFollowsTheOtherPilot()
    {
        if (Environment.GetEnvironmentVariable("FSC_A220") != "ground") return;
        using var sim = new SimClient("FSC A220 test");
        var net = new OnePilot();
        using var settings = new Settings();
        using var master = new MasterSwitch(sim, net, "me");
        using var panels = new PanelServer();
        using var env = new EnvironmentSync(sim, net);
        var captured = new BehaviorControlOverrideState();
        using var position = new PositionAuthority(sim, net, master, settings, "me", captured, new GsxTug());
        using var app = new Coordinator(sim, net, master, panels, env, position, settings, captured);
        var profile = Definitions.Load(A220Tests.CopyProfile());
        var hurts = new System.Text.RegularExpressions.Regex("Fire|FIRE|Bottle|Engine|Eng Start|Disc$|DISC|RAT|RAM|Ram Air|HYD|Hyd|PFCC|Ditching|DITCH|Oxygen|OXY|Evac|EVAC|Depress|PRESS_COVER|Transmitter|Gear|GEAR|BATTERY|Batt|Gen Off|External Power|Boost|Parking|Emer|Circuit|PAUSE|Bus Iso|Cabin Power|APU|Bleed|Pack|Flight Plan|Maint|Erase|AP Master|AT Master|FG |AUTOPILOT|KOHLSMAN|Alternate|ALTN|ALT_FLAP|Pilot Event|TLA|FREQUENCY|TRANSPONDER|Nose Steer|SIM ON|Man Press|Manual Rate|Selected FPA|TRIM|Stab|PAYLOAD|ACP|Tx Channel");
        var all = profile.Where(d => d.Shared && !d.Watch && d.Get[0] is 'A' or 'L' or 'B' && d.Shared && !hurts.IsMatch(d.Get)).ToList();
        var now = new Dictionary<string, double>();
        foreach (var d in all) sim.Stream(d.Get, d.Units).Subscribe(v => { try { var x = Convert.ToDouble(v); lock (now) now[d.Get] = x; } catch { } });
        app.Load(profile);
        Assert.True(Convert.ToDouble(sim.Stream("A:SIM ON GROUND", "bool").FirstAsync().Timeout(TimeSpan.FromSeconds(8)).Wait()) == 1, "only on the ground");
        Thread.Sleep(4000);
        double Now(string n) { lock (now) return now.GetValueOrDefault(n, double.NaN); }
        void Peer(string n, double v) => net.In.OnNext(new Coordinator.Update(n, v));
        static double Other(Definition d, double v) => d.Get.Contains("FLAPS") ? (v > 0.1 ? 0 : 0.2) : v is 0 or 1 ? 1 - v : v > 1 && v == Math.Round(v) ? v - 1 : v > 0.5 ? v - 0.3 : v + 0.3;
        static bool Presses(Definition d) => d.SetText?.TrimEnd('"').EndsWith(": ''") == true;
        var start = all.ToDictionary(d => d.Get, d => Now(d.Get));
        output.WriteLine($"NOVALUE {string.Join(", ", all.Where(d => double.IsNaN(start[d.Get])).Select(d => d.Get))}");
        var good = 0;
        foreach (var group in all.Where(d => !double.IsNaN(start[d.Get])).Chunk(12))
        {
            lock (net.Sent) net.Sent.Clear();
            foreach (var d in group) Peer(d.Get, Other(d, start[d.Get]));
            Thread.Sleep(1100);
            var at = group.ToDictionary(d => d.Get, d => Now(d.Get));
            foreach (var d in group) Peer(d.Get, start[d.Get]);
            Thread.Sleep(1100);
            foreach (var d in group)
            {
                double want = Other(d, start[d.Get]), was = start[d.Get], back = Now(d.Get);
                string sent; lock (net.Sent) sent = string.Join(" ", net.Sent.Where(s => s.Name == d.Get).Select(s => $"{s.Value:0.###}"));
                bool there = Math.Abs(at[d.Get] - want) < 0.03 * Math.Max(1, Math.Abs(want)), home = Math.Abs(back - was) < 0.03 * Math.Max(1, Math.Abs(was));
                if (there && home && sent.Length == 0) good++;
                else output.WriteLine($"{(Presses(d) ? "PRESS" : there && home ? "ECHO" : "BAD")} {d.Get}: {was:0.###} -> {at[d.Get]:0.###} (wanted {want:0.###}) -> {back:0.###}{(sent.Length > 0 ? " sent back " + sent : "")}");
            }
        }
        // Trims: the elevator's by clicks, the rudder's directly.
        const string Elev = "A:ELEVATOR TRIM POSITION", Rud = "A:RUDDER TRIM PCT";
        double V(string n) => Convert.ToDouble(sim.Stream(n, profile.Single(d => d.Get == n).Units).FirstAsync().Timeout(TimeSpan.FromSeconds(5)).Wait());
        double e0 = V(Elev), r0 = V(Rud);
        lock (net.Sent) net.Sent.Clear();
        foreach (var (n, want, near) in new[] { (Elev, e0 + 0.5, 0.012), (Elev, e0, 0.012), (Rud, r0 + 0.083, 0.0005), (Rud, r0, 0.0005) })
        {
            Peer(n, want);
            var t = Stopwatch.StartNew();
            SpinWait.SpinUntil(() => { Thread.Sleep(50); return Math.Abs(V(n) - want) < near; }, 8000);
            var took = t.Elapsed.TotalSeconds; Thread.Sleep(500);
            output.WriteLine($"{(Math.Abs(V(n) - want) < near ? "OK " : "BAD")} {n}: {V(n):0.###} (wanted {want:0.###}) after {took:0.0} s");
        }
        lock (net.Sent) output.WriteLine($"trim sent back: {string.Join(" ", net.Sent.Where(s => s.Name.Contains("TRIM")).Select(s => $"{s.Value:0.###}"))}");
        output.WriteLine($"OK {good} of {all.Count} follow and come back");
    }

    // One plain switch, 14 times on and off with its neighbours: does every change arrive, in order?
    [Fact]
    public void OneSwitchManyTimes()
    {
        if (Environment.GetEnvironmentVariable("FSC_A220") != "again") return;
        using var sim = new SimClient("FSC A220 test");
        string[] names = ["L:A22X R Altimeter HPA", "L:A22X L Altimeter HPA"];
        var now = new Dictionary<string, double>();
        var clock = Stopwatch.StartNew();
        var log = new List<string>();
        using var subs = new System.Reactive.Disposables.CompositeDisposable(names.Select(n => sim.Stream(n, "Number").Subscribe(v => { lock (now) { now[n] = Convert.ToDouble(v); log.Add($"{clock.Elapsed.TotalSeconds:0.00} {n[7]}={v}"); } })));
        Thread.Sleep(2500);
        for (var i = 0; i < 14; i++)
        {
            foreach (var n in names) { lock (now) log.Add($"{clock.Elapsed.TotalSeconds:0.00} write {n[7]} {(i + 1) % 2}"); new Definition(true, n + ", Number", null, null).ApplyTo(sim, (double)((i + 1) % 2), now[n], fromPeer: true); }
            Thread.Sleep(700);
            lock (now) foreach (var n in names) if (now[n] != (i + 1) % 2) output.WriteLine($"BAD {n} round {i}: {now[n]}");
        }
        lock (now) output.WriteLine(string.Join(" | ", log));
    }

    // The displays: run by a lab script that puts the new display scripts into the live page first. Its own page
    // change goes out, the other pilot's comes in without being sent back, and so does the page their click leads
    // to.
    [Fact]
    public void DisplaysKeepTheSamePage()
    {
        if (Environment.GetEnvironmentVariable("FSC_A220") != "screens") return;
        var to = Path.Combine(AppContext.BaseDirectory, "Extras");
        var from = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(from, "FsCopilot.sln"))) from = Path.GetDirectoryName(from)!;
        Directory.CreateDirectory(to);
        File.Copy(Path.Combine(from, "Extras", "synaptic-a220.yaml"), Path.Combine(to, "synaptic-a220.yaml"), true);
        using var sim = new SimClient("FSC A220 test");
        var net = new OnePilot();
        using var settings = new Settings();
        using var master = new MasterSwitch(sim, net, "me");
        using var panels = new PanelServer();
        using var env = new EnvironmentSync(sim, net);
        var captured = new BehaviorControlOverrideState();
        using var position = new PositionAuthority(sim, net, master, settings, "me", captured, new GsxTug());
        using var app = new Coordinator(sim, net, master, panels, env, position, settings, captured);
        app.Load(Definitions.Load(A220Tests.CopyProfile()));
        string V(string n) => "L:FSC_PAGE_" + n;
        double Now(string n) => Convert.ToDouble(sim.Stream(V(n), "Number").FirstAsync().Timeout(TimeSpan.FromSeconds(4)).Wait());
        string Sent() { lock (net.Sent) { var s = string.Join(" ", net.Sent.Where(x => x.Name.StartsWith("L:FSC_PAGE_")).Select(x => $"{x.Name[11..]}={x.Value}")); net.Sent.Clear(); return s; } }
        void Peer(string n, double v) => net.In.OnNext(new Coordinator.Update(V(n), v));
        SpinWait.SpinUntil(() => { Thread.Sleep(100); return panels.PanelOf("DisplayUnits") != ReplayOrder.Panel.None; }, 12000);
        output.WriteLine($"display: {panels.PanelOf("DisplayUnits")}");
        Thread.Sleep(2500);
        var names = new[] { "DUS_2_1_MFW", "DUS_2_1_FMS", "DUS_2_1_CHECKLIST", "DUS_5_1_SYNOPTIC", "MAP_3_RANGE", "MAP_3_OVERLAYS_1", "MAP_2_SYMBOLS_4" };
        var before = names.ToDictionary(n => n, Now);
        output.WriteLine("start " + string.Join(" ", before.Select(x => $"{x.Key}={x.Value}")));
        Sent();
        sim.Execute("(>H:A220_CTP_FMS_1)"); Thread.Sleep(900);
        output.WriteLine($"own page key: {Now("DUS_2_1_MFW")}, sent [{Sent()}]");
        Thread.Sleep(3200);                                    // "this pilot moved since" is over
        foreach (var (n, v) in new[] { ("DUS_2_1_MFW", 4.0), ("DUS_2_1_CHECKLIST", 2.0), ("DUS_5_1_SYNOPTIC", 3.0), ("MAP_3_RANGE", 6.0), ("MAP_3_OVERLAYS_1", 1 - before["MAP_3_OVERLAYS_1"]), ("MAP_2_SYMBOLS_4", 1 - before["MAP_2_SYMBOLS_4"]) })
        {
            var t = Stopwatch.StartNew(); Peer(n, v);
            SpinWait.SpinUntil(() => { Thread.Sleep(30); return Now(n) == v; }, 6000);
            output.WriteLine($"{(Now(n) == v ? "OK " : "BAD")} {n} -> {v} in {t.Elapsed.TotalSeconds:0.0} s, sent back [{Sent()}]");
        }
        // Everything at once, as when joining.
        foreach (var (n, v) in before) Peer(n, v);
        Thread.Sleep(5000);
        output.WriteLine($"{(before.All(x => Now(x.Key) == x.Value) ? "OK " : "BAD")} all at once: {string.Join(" ", names.Select(n => $"{n}={Now(n)}"))}, sent back [{Sent()}]");
        // Their click, then the page it led to on their side.
        net.In.OnNext(new PointerEvent("DisplayUnits", 1, 1, 0, PointerKind.Press, 0, 80, 0, 0.2503f, 0.0333f, 0.2503f, 0.0333f, PointerEvent.NoPath));
        Thread.Sleep(150); Peer("DUS_2_1_CHECKLIST", 2);
        Thread.Sleep(4500);
        output.WriteLine($"their click: checklist {Now("DUS_2_1_CHECKLIST")} (wanted 2), sent back [{Sent()}]");
        Peer("DUS_2_1_CHECKLIST", before["DUS_2_1_CHECKLIST"]); Thread.Sleep(5000);
        output.WriteLine($"put back: {Now("DUS_2_1_CHECKLIST")}");
    }

    // Does the aircraft say its own "dual input"? Only the simulator's volume meter is read, nothing is recorded.
    [Fact]
    public void TheAircraftsOwnCalls()
    {
        if (Environment.GetEnvironmentVariable("FSC_A220") != "calls") return;
        using var sim = new SimClient("FSC A220 test");
        using var devices = new NAudio.CoreAudioApi.MMDeviceEnumerator();
        using var device = devices.GetDefaultAudioEndpoint(NAudio.CoreAudioApi.DataFlow.Render, NAudio.CoreAudioApi.Role.Multimedia);
        var sessions = device.AudioSessionManager.Sessions;
        var mine = Enumerable.Range(0, sessions.Count).Select(i => sessions[i])
            .Where(s => { try { return Process.GetProcessById((int)s.GetProcessID).ProcessName.Contains("FlightSimulator", StringComparison.OrdinalIgnoreCase); } catch { return false; } }).ToList();
        output.WriteLine($"simulator sessions on this output: {mine.Count}, volume {string.Join(" ", mine.Select(s => s.SimpleAudioVolume.Volume.ToString("0.00")))}, muted {string.Join(" ", mine.Select(s => s.SimpleAudioVolume.Mute))}");
        double Peak() => mine.Count == 0 ? 0 : mine.Max(s => s.AudioMeterInformation.MasterPeakValue);
        string Listen(double seconds, Action? each)
        {
            var o = new List<double>(); var t = Stopwatch.StartNew(); var slot = 0.0;
            while (t.Elapsed.TotalSeconds < seconds) { each?.Invoke(); slot = Math.Max(slot, Peak()); if (t.Elapsed.TotalSeconds > (o.Count + 1) * 0.25) { o.Add(slot); slot = 0; } Thread.Sleep(15); }
            return string.Join(" ", o.Select(x => x.ToString("0.00")));
        }
        Thread.Sleep(1500);
        if (Environment.GetEnvironmentVariable("FSC_LISTEN") is { } seconds) { output.WriteLine($"heard {Listen(double.Parse(seconds), null)}"); return; }
        // Heard only when the simulator isn't muted in the volume mixer: waits for that, 40 s at most.
        var wait = Stopwatch.StartNew();
        while (mine.All(s => s.SimpleAudioVolume.Mute) && wait.Elapsed.TotalSeconds < 40) Thread.Sleep(200);
        output.WriteLine($"muted now: {mine.All(s => s.SimpleAudioVolume.Mute)}, after {wait.Elapsed.TotalSeconds:0} s");
        const string Dual = "L:A22X Aural Dual Input";
        foreach (var (what, ms, act) in new (string, int, Action)[]
                 {
                     ("left, direct", 1500, () => sim.Set("L:A22X Aural Priority Left", "Bool", [1.0])),
                     ("left, bridge", 1500, () => sim.Execute("1 (>L:A22X Aural Priority Left, Bool)")),
                     ("right, bridge", 1500, () => sim.Execute("1 (>L:A22X Aural Priority Right, Bool)")),
                     ("dual, bridge", 1500, () => sim.Execute($"1 (>{Dual}, Bool)")),
                 })
        {
            var from = Stopwatch.StartNew(); act();
            var fast = ms == 0 ? Task.CompletedTask : Task.Factory.StartNew(() => { while (from.ElapsedMilliseconds < ms) { act(); Thread.Sleep(1); } }, TaskCreationOptions.LongRunning);
            output.WriteLine($"{what,-15} {Listen(3.4, null)}"); fast.Wait();
        }
    }

    // How many of 15 short presses the app sees, by each way it can watch a variable.
    [Fact]
    public void ShortPressesAreSeen()
    {
        if (Environment.GetEnvironmentVariable("FSC_A220") != "press") return;
        using var sim = new SimClient("FSC A220 test");
        var seen = new Dictionary<string, List<string>>();
        var clock = Stopwatch.StartNew();
        foreach (var n in new[] { "L:A22X L Chrono", "l:A22X L Chrono", "A:AUTOPILOT HEADING LOCK DIR" })
        {
            seen[n] = [];
            sim.Stream(n, n[0] == 'A' ? "Degrees" : "Number").Subscribe(v => { lock (seen) seen[n].Add($"{clock.ElapsedMilliseconds}:{v}"); }, e => { lock (seen) seen[n].Add(e.Message); });
        }
        Thread.Sleep(3000);
        for (var i = 0; i < 15; i++) { sim.Execute("1 (>B:AIRLINER_FCU_CHRONO_1_Set)"); Thread.Sleep(330 + i * 7); }
        sim.Execute("(>K:HEADING_BUG_INC)"); Thread.Sleep(300); sim.Execute("(>K:HEADING_BUG_DEC)"); Thread.Sleep(500);
        lock (seen) foreach (var (n, c) in seen) output.WriteLine($"OK {n}: {c.Count(x => x.EndsWith(":1"))} of 15 | {string.Join(" ", c.Take(14))}");
    }

    // What the pilot types on the real keyboard, and the SimBrief ID: run by a lab script that puts the new
    // display scripts into the live keyboard page and tablets. First this PC follows the other pilot, then it's in
    // control and everything that goes out is listed for FSC_LISTEN seconds. The SimBrief ID itself is never
    // shown.
    [Fact]
    public void TheRealKeyboardGoesToTheOtherPilot()
    {
        if (Environment.GetEnvironmentVariable("FSC_A220") != "type") return;
        var to = Path.Combine(AppContext.BaseDirectory, "Extras");
        var from = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(from, "FsCopilot.sln"))) from = Path.GetDirectoryName(from)!;
        Directory.CreateDirectory(to);
        File.Copy(Path.Combine(from, "Extras", "synaptic-a220.yaml"), Path.Combine(to, "synaptic-a220.yaml"), true);
        using var sim = new SimClient("FSC A220 test");
        var net = new OnePilot { Connecting = Observable.Return(false).Concat(Observable.Never<bool>()) };
        using var settings = new Settings();
        using var master = new MasterSwitch(sim, net, "me");
        using var panels = new PanelServer();
        using var env = new EnvironmentSync(sim, net);
        var captured = new BehaviorControlOverrideState();
        using var position = new PositionAuthority(sim, net, master, settings, "me", captured, new GsxTug());
        using var app = new Coordinator(sim, net, master, panels, env, position, settings, captured);
        app.Load(Definitions.Load(A220Tests.CopyProfile()));
        var clock = Stopwatch.StartNew();
        using var _ = net.Out.Subscribe(o =>
        {
            var line = o switch
            {
                Coordinator.SessionField { Field: "keyboard" } f => $"typed line {f.Value}",
                Coordinator.SessionField f => $"{f.Field}: {f.Value.Length} characters",
                PointerEvent { Button: 243 } e => $"tablet key {e.HoldMs} on {e.Key}",
                PointerEvent e => $"click on {e.Key} at {e.DownX:0.00} {e.DownY:0.00}",
                Coordinator.Update u when u.Name.StartsWith("H:A220_KBD") => u.Name,
                _ => null
            };
            if (line != null) lock (clock) output.WriteLine($"{clock.Elapsed.TotalSeconds,5:0.0} {line}");
        });
        SpinWait.SpinUntil(() => { Thread.Sleep(100); return panels.PanelOf("MKP|side=left") != ReplayOrder.Panel.None && panels.PanelOf("efbA220_2|Index=2") != ReplayOrder.Panel.None; }, 6000);
        output.WriteLine($"pages: {panels.PanelOf("MKP|side=left")} {panels.PanelOf("efbA220_1|Index=1")} {panels.PanelOf("efbA220_2|Index=2")}");
        if (Environment.GetEnvironmentVariable("FSC_FOLLOW") == "1")
        {
            master.Join();
            net.Here.OnNext([new Peer("you", "Other", 20, 0, Peer.TransportKind.Direct, true)]);
            Thread.Sleep(1500);
            net.In.OnNext(new Coordinator.SessionField("streamermode_simbrief_input", "CREW-TEST"));
            net.In.OnNext(new Coordinator.SessionField("keyboard", "\"KLM123/\""));
            var options = new[] { ("L:INI_SHOW_THROTTLE_POS_ON_EICAS", 1.0), ("L:INI_CABIN_LIGHTING_OPTION", 2.0), ("L:INI_PAUSE_AT_TOD_DISTANCE", 15.0), ("L:INI_IRS_ALIGNMENT_TIME", 2.0) };
            double Is(string n) => Convert.ToDouble(sim.Stream(n, "Number").FirstAsync().Timeout(TimeSpan.FromSeconds(4)).Wait());
            string All() => string.Join(" ", options.Select(o => Is(o.Item1)));
            var mine = All();
            for (var round = 1; round <= 5; round++)
            {
                foreach (var (n, v) in options) net.In.OnNext(new Coordinator.Update(n, v));
                Thread.Sleep(800);
                var during = All();
                net.Here.OnNext([]); app.EndSync(); Thread.Sleep(1800);
                output.WriteLine($"{(All() == mine ? "OK " : "BAD")} options: mine {mine}, in the session {during}, after it {All()}");
                net.Here.OnNext([new Peer("you", "Other", 20, 0, Peer.TransportKind.Direct, true)]);
                Thread.Sleep(400);
            }
            net.Here.OnNext([new Peer("you", "Other", 20, 0, Peer.TransportKind.Direct, true)]);
            Thread.Sleep(500);
        }
        else net.Here.OnNext([new Peer("you", "Other", 20, 0, Peer.TransportKind.Direct, true)]);
        Thread.Sleep(TimeSpan.FromSeconds(double.Parse(Environment.GetEnvironmentVariable("FSC_LISTEN") ?? "20")));
        net.Here.OnNext([]);
        app.EndSync();
        Thread.Sleep(2500);
        master.TakeControl();
    }

    [Fact]
    public void TheOtherPilotsHandsOnTheRealAircraft()
    {
        if (Environment.GetEnvironmentVariable("FSC_A220") != "1") return;
        using var sim = new SimClient("FSC A220 test");
        var net = new OnePilot();
        using var settings = new Settings();
        using var master = new MasterSwitch(sim, net, "me");
        using var panels = new PanelServer();
        using var env = new EnvironmentSync(sim, net);
        var captured = new BehaviorControlOverrideState();
        using var position = new PositionAuthority(sim, net, master, settings, "me", captured, new GsxTug());
        using var app = new Coordinator(sim, net, master, panels, env, position, settings, captured);
        var profile = Definitions.Load(A220Tests.CopyProfile());
        var now = new Dictionary<string, double>();
        var presses = new Dictionary<string, int>();
        foreach (var d in profile.Where(d => d.Get[0] is 'A' or 'L' && (d.Chased || d.Get.StartsWith("A:KOHLSMAN") || d.Get.Contains("Chrono") || d.Get.Contains("Speed Mode") || d.Get.Contains("Altimeter") || d.Get.Contains("TLA"))))
            sim.Stream(d.Get, d.Units).Subscribe(v =>
            {
                var x = Convert.ToDouble(v);
                lock (now) { if (x == 1 && now.TryGetValue(d.Get, out var was) && was == 0) presses[d.Get] = presses.GetValueOrDefault(d.Get) + 1; now[d.Get] = x; }
            });
        app.Load(profile);
        Assert.True(SpinWait.SpinUntil(() => { lock (now) return now.Count > 20; }, 15000));
        Thread.Sleep(1500);
        var bad = new List<string>();
        double Now(string n) { lock (now) return now.GetValueOrDefault(n, double.NaN); }
        void Peer(string n, double v) => net.In.OnNext(new Coordinator.Update(n, v));
        void Clear() { lock (net.Sent) net.Sent.Clear(); }
        string Back(params string[] names) { lock (net.Sent) return string.Join(" ", net.Sent.Where(s => names.Length == 0 || names.Contains(s.Name)).Select(s => $"{s.Name[2..]}={s.Value:0.###}")); }
        void Reach(string what, string n, double want, double near, int ms, bool quiet = true)
        {
            var t = Stopwatch.StartNew();
            var ok = SpinWait.SpinUntil(() => Math.Abs(Now(n) - want) < near, ms);
            var s = t.Elapsed.TotalSeconds;
            Thread.Sleep(400);
            ok &= Math.Abs(Now(n) - want) < near;
            var back = Back(n);
            if (quiet && back.Length > 0) ok = false;
            output.WriteLine($"{(ok ? "OK " : "BAD")} {what}: {Now(n):0.####} (wanted {want:0.####}) after {s:0.0} s{(back.Length > 0 ? ", sent back: " + back : "")}");
            if (!ok) bad.Add(what);
            Clear();
        }
        const string Hdg = "A:AUTOPILOT HEADING LOCK DIR", Spd = "A:AUTOPILOT AIRSPEED HOLD VAR", Alt = "A:AUTOPILOT ALTITUDE LOCK VAR", Vs = "A:AUTOPILOT VERTICAL HOLD VAR",
            Fpa = "L:A22X Selected FPA", Mode = "L:A22X FG Speed Mode", Fg = "L:A22X FG ";
        Clear();
        double Read(string n, string units) => Convert.ToDouble(sim.Stream(n, units).FirstAsync().Timeout(TimeSpan.FromSeconds(5)).Wait());
        Assert.True(Read("A:PLANE ALT ABOVE GROUND", "feet") > 4000, "too low for this test");
        var h = Now(Hdg);
        double startAlt = Now(Alt), startMode = Now(Mode), startSpeed = Now(Spd), startHpa = Now("L:A22X L Altimeter HPA");
        var qnh = new[] { 1, 2, 3 }.ToDictionary(i => i, i => (Mb: Now($"A:KOHLSMAN SETTING MB:{i}"), Std: Now($"A:KOHLSMAN SETTING STD:{i}")));
        output.WriteLine($"start: heading {h}, altitude {startAlt}, speed {startSpeed}, speed mode {startMode}, altimeters {string.Join(" ", qnh.Values)}");
        try
        {

        // Knobs.
        Peer(Hdg, (h + 340) % 360); Reach("heading 20 left", Hdg, (h + 340) % 360, 0.5, 6000);
        for (var i = 1; i <= 30; i++) { Peer(Hdg, (h + 340 + i) % 360); Thread.Sleep(30); }
        Reach("heading spun 30 right in a second", Hdg, (h + 10) % 360, 0.5, 6000);
        Peer(Mode, 1); Thread.Sleep(1200); Clear();
        Peer(Spd, 225); Reach("speed 225", Spd, 225, 0.5, 6000);
        var a = Math.Round(Now(Alt) / 1000) * 1000;
        Peer(Alt, a + 3000); Reach("altitude +3000", Alt, a + 3000, 50, 6000);
        Peer(Fg + "Altitude Fine", 1); Peer(Alt, a + 3300); Reach("altitude +300 fine", Alt, a + 3300, 50, 6000);
        Peer(Fg + "Altitude Fine", 0); Reach("fine off", Fg + "Altitude Fine", 0, 0.5, 3000);

        // This pilot's own hand.
        for (var i = 0; i < 3; i++) { sim.Execute("(>K:HEADING_BUG_INC)"); Thread.Sleep(150); }
        Thread.Sleep(500);
        var own = Back(Hdg); output.WriteLine($"{(own.EndsWith($"={Now(Hdg):0.###}") ? "OK " : "BAD")} my own heading turn is sent: {own}"); if (own.Length == 0) bad.Add("own turn"); Clear();

        // Modes, with the old mode's "off" right behind, as it comes from the other PC.
        Peer(Fg + "Vertical Speed", 1); Peer(Fg + "Flight Path Angle", 0); Peer(Vs, 700); Reach("V/S mode with 700", Vs, 700, 50, 8000); Reach("  V/S on", Fg + "Vertical Speed", 1, 0.5, 100); 
        Peer(Fg + "Flight Path Angle", 1); Peer(Fg + "Vertical Speed", 0); Peer(Fpa, 0.01396); Reach("FPA mode with 0.8", Fpa, 0.01396, 0.0008, 8000);
        Peer(Fg + "LNAV", 1); Reach("NAV", Fg + "LNAV", 1, 0.5, 3000);
        Peer(Fg + "LNAV", 0); Peer(Fg + "Approach", 1); Reach("NAV to APPR", Fg + "Approach", 1, 0.5, 3000); Thread.Sleep(1000); Reach("  still APPR", Fg + "Approach", 1, 0.5, 100); Reach("  NAV off", Fg + "LNAV", 0, 0.5, 100);
        Peer(Fg + "Approach", 0); Peer(Fg + "LNAV", 1); Reach("APPR to NAV", Fg + "LNAV", 1, 0.5, 3000); Thread.Sleep(600); Reach("  APPR off", Fg + "Approach", 0, 0.5, 100);
        Peer(Fg + "LNAV", 0); Reach("back to HDG", Fg + "LNAV", 0, 0.5, 3000);
        Peer("L:A22X AT Master", 0); Reach("autothrust off", "L:A22X AT Master", 0, 0.5, 3000);
        foreach (var angle in new[] { 0.62, 0.70 })
        {
            foreach (var n in new[] { 1, 2 }) sim.ExecuteLatest("lever" + n, profile.Single(d => d.Get == $"L:A22X Throttle {n} TLA").Set(angle, Now($"L:A22X Throttle {n} TLA")));
            Reach($"lever angle {angle}", "L:A22X Throttle 2 TLA", angle, 0.003, 2000, quiet: false);
        }
        Peer("L:A22X AT Master", 1); Reach("autothrust on", "L:A22X AT Master", 1, 0.5, 3000);

        // Altimeters.
        foreach (var (n, i) in new[] { ("L", 1), ("R", 2), ("ISI", 3) })
        {
            string Mb = $"A:KOHLSMAN SETTING MB:{i}", Std = $"A:KOHLSMAN SETTING STD:{i}";
            Peer(Std, 0); Thread.Sleep(600); Clear();
            Peer(Mb, 998.98); Reach($"{n} altimeter 998.98", Mb, 998.98, 0.2, 5000);
            Peer(Mb, 1013.25); Peer(Std, 1); Reach($"{n} standard", Std, 1, 0.5, 3000); Reach($"  value", Mb, 1013.25, 0.2, 100);
            Peer(Std, 0); Peer(Mb, 1020.0); Reach($"{n} out of standard to 1020", Mb, 1020.0, 0.2, 6000); Reach("  standard off", Std, 0, 0.5, 100);
        }
        Peer("L:A22X L Altimeter HPA", 1); Thread.Sleep(500); Peer("A:KOHLSMAN SETTING MB:1", 1007); Reach("L in hPa 1007", "A:KOHLSMAN SETTING MB:1", 1007, 0.2, 5000);
        Peer("L:A22X L Altimeter HPA", 0);

        // A press from the other pilot: nothing of it's sent back, or it would be pressed again and again. (That
        // the press lands was counted through the bridge: 8 of 8. Real clicks are seen here, 11 of 11.)
        Clear();
        for (var i = 0; i < 5; i++) { Peer("L:A22X L Chrono", 1); Thread.Sleep(60); Peer("L:A22X L Chrono", 0); Thread.Sleep(300); }
        var echo = Back("L:A22X L Chrono"); output.WriteLine($"{(echo.Length == 0 ? "OK " : "BAD")} chrono presses are not sent back {echo}"); if (echo.Length > 0) bad.Add("chrono");
        }
        finally
        {
            // Level, and everything as it was.
            sim.Execute("1 (>B:AIRLINER_FCU_ALT_Set)");
            Peer(Alt, startAlt); Peer(Hdg, h); if (startMode == 1) Peer(Spd, startSpeed);
            foreach (var (i, q) in qnh) { Peer($"A:KOHLSMAN SETTING STD:{i}", 0); Peer($"A:KOHLSMAN SETTING MB:{i}", q.Mb); if (q.Std == 1) Peer($"A:KOHLSMAN SETTING STD:{i}", 1); }
            Peer("L:A22X L Altimeter HPA", startHpa);
            Thread.Sleep(5000);
            Peer(Mode, startMode); Thread.Sleep(700);
            output.WriteLine($"end: heading {Now(Hdg)}, altitude {Now(Alt)}, speed {Now(Spd)}, mode {Now(Mode)}, level {Now(Fg + "Altitude")}, autothrust {Now("L:A22X AT Master")}, V/S {Read("A:VERTICAL SPEED", "feet per minute"):0}, QNH {Now("A:KOHLSMAN SETTING MB:1"):0.##} {Now("A:KOHLSMAN SETTING MB:2"):0.##} {Now("A:KOHLSMAN SETTING MB:3"):0.##}");
        }
        Assert.True(bad.Count == 0, string.Join("; ", bad));
    }
}

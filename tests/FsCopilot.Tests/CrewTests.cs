using Settings = FsCopilot.Settings;
using System.Collections;
using System.Collections.Concurrent;
using System.Globalization;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using FsCopilot.Connection;
using FsCopilot.Network;
using FsCopilot.Simulation;

/// <summary>Everybody aboard on one table: what one sends goes through the real codecs to all others, in order.</summary>
internal sealed class CrewNet(string id) : INetwork
{
    private readonly Subject<object> _in = new();
    private readonly BehaviorSubject<ICollection<Peer>> _people = new(Array.Empty<Peer>());
    private readonly ConcurrentDictionary<Type, Func<object, object>> _codecs = new();
    private readonly Channel<object> _queue = Channel.CreateUnbounded<object>();
    private readonly Dictionary<string, CrewNet> _others = [];
    public readonly ConcurrentQueue<object> Sent = new();
    public string Id => id;
    /// <summary>In a passenger seat, for everybody.</summary>
    public bool Rides;
    public bool IsPassenger => Rides;
    public bool IsPassengerPeer(string peer) { lock (_others) return _others.TryGetValue(peer, out var o) && o.Rides; }
    public void Ride(bool on)
    {
        Rides = on;
        CrewNet[] all;
        lock (_others) all = _others.Values.ToArray();
        foreach (var o in all) o.Tell();
    }

    public static CrewNet Make(string id)
    {
        var net = new CrewNet(id);
        Task.Run(async () => { await foreach (var p in net._queue.Reader.ReadAllAsync()) lock (net._in) net._in.OnNext(p); });
        return net;
    }

    public static void Join(CrewNet a, CrewNet b) { a.Add(b); b.Add(a); }
    /// <summary>One leaves and another comes before anybody looked: the number stays the same.</summary>
    public static void Swap(CrewNet stays, CrewNet goes, CrewNet comes)
    {
        lock (stays._others) { stays._others.Remove(goes.Id); stays._others[comes.Id] = comes; }
        goes.Drop(stays);
        comes.Add(stays);
        stays.Tell();
    }
    public static void Part(CrewNet a, CrewNet b) { a.Drop(b); b.Drop(a); }
    private void Add(CrewNet o) { lock (_others) _others[o.Id] = o; Tell(); }
    private void Drop(CrewNet o) { lock (_others) _others.Remove(o.Id); Tell(); }
    private void Tell()
    {
        Peer[] now;
        lock (_others) now = _others.Select(o => (Peer)RuntimeHelpers.GetUninitializedObject(typeof(Peer)) with { PeerId = o.Key, Name = o.Key.ToUpperInvariant(), Connected = true, Passenger = o.Value.Rides }).ToArray();
        _people.OnNext(now);
    }

    public IObservable<ICollection<Peer>> Peers => _people;
    public IObservable<bool> Connecting => Observable.Return(false);
    public IObservable<string> PeerLeft => Observable.Never<string>();
    public Task<ConnectionResult> Connect(string target, CancellationToken ct) => throw new NotSupportedException();
    public void Disconnect() { CrewNet[] all; lock (_others) all = _others.Values.ToArray(); foreach (var o in all) Part(this, o); }
    public void DrainDisconnect(TimeSpan grace) { }
    public void SendAll<TPacket>(TPacket packet, bool unreliable = false) where TPacket : notnull
    {
        Sent.Enqueue(packet);
        var wire = _codecs.TryGetValue(typeof(TPacket), out var codec) ? codec(packet) : packet;
        lock (_others) foreach (var o in _others.Values) o._queue.Writer.TryWrite(wire);
    }
    public void SendAll<TPacket>(TPacket packet, Delivery delivery) where TPacket : notnull => SendAll(packet);
    public void RegisterPacket<TPacket, TCodec>() where TPacket : notnull where TCodec : IPacketCodec<TPacket>, new() =>
        _codecs[typeof(TPacket)] = p =>
        {
            using var m = new MemoryStream();
            new TCodec().Encode((TPacket)p, new BinaryWriter(m));
            m.Position = 0;
            return new TCodec().Decode(new BinaryReader(m));
        };
    public IObservable<TPacket> Stream<TPacket>() => _in.OfType<TPacket>();
    public void ResetPacketLoss() { }
}

/// <summary>One PC of the crew with the app's own sharing code. The aircraft is a table of values: no simulator, no window.</summary>
internal sealed class CrewPc : IDisposable
{
    public readonly CrewNet Net;
    public readonly Settings Settings = new();
    public readonly MasterSwitch Master;
    public readonly Crew Crew;
    public readonly CrewCheck Check;
    public readonly Coordinator App;
    public readonly ConcurrentQueue<string> Said = new();
    private readonly SimClient _sim = Bare<SimClient>();
    private readonly Dictionary<string, BehaviorSubject<object>> _aircraft = new();

    public CrewPc(string id, CrewPost role, Definitions profile, string seat = "cpt")
    {
        Net = CrewNet.Make(id);
        // Never written to the disk: whoever runs the tests keeps their own.
        Field(Settings, "_pending").SetValue(Settings, new Timer(_ => { }));
        Settings.Role = role;
        Settings.Seat = seat;
        var streams = (ConcurrentDictionary<string, object>)Field(_sim, "_streams").GetValue(_sim)!;
        foreach (var def in profile)
            streams["SimVar_" + def.Get] = _aircraft[def.Get] = new BehaviorSubject<object>(0.0);
        // What the app writes into the aircraft: "1 (>L:NAME)".
        var producer = Field(_sim, "_producer").GetValue(_sim)!;
        var queue = (Channel<Action<Microsoft.FlightSimulator.SimConnect.SimConnect>>)Field(producer, "_queue").GetValue(producer)!;
        Task.Run(async () =>
        {
            await foreach (var write in queue.Reader.ReadAllAsync())
                if (Texts(write.Target).Select(t => Regex.Match(t, @"^(\S+) \(>([^,)]+).*\)$")).FirstOrDefault(m => m.Success) is { } m &&
                    _aircraft.TryGetValue(m.Groups[2].Value, out var v))
                    Put(v, double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture));
        });
        Master = new MasterSwitch(_sim, Net, id);
        Crew = new Crew(Net, Settings, Master);
        Crew.Said += Said.Enqueue;
        Check = new CrewCheck(Net, Settings, id);
        var env = Bare<EnvironmentSync>();
        Field(env, "_hasAircraft").SetValue(env, true);      // loaded long ago
        App = new Coordinator(_sim, Net, Master, Bare<PanelServer>(), env, Bare<PositionAuthority>(), Settings, new BehaviorControlOverrideState(), Crew);
        App.Load(profile);
    }

    public double this[string name]
    {
        get => Convert.ToDouble(_aircraft[name].Value);
        set => Put(_aircraft[name], value);      // the pilot's hand
    }

    // The sim only reports what is different from before.
    private static void Put(BehaviorSubject<object> v, double value)
    {
        lock (v) if (Convert.ToDouble(v.Value) != value) v.OnNext(value);
    }

    public void Dispose() { App.Dispose(); Check.Dispose(); Crew.Dispose(); Master.Dispose(); }

    private static IEnumerable<string> Texts(object? closure)
    {
        if (closure is null) yield break;
        foreach (var f in closure.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            if (f.GetValue(closure) is string s) yield return s;
            else if (f.FieldType.Name.Contains("DisplayClass")) foreach (var t in Texts(f.GetValue(closure))) yield return t;
    }

    private static FieldInfo Field(object o, string name) => o.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;

    // Made without its constructor, which would open a connection, a port or a thread: only the empty lists and streams.
    private static T Bare<T>() => (T)Bare(typeof(T));
    private static object Bare(Type type)
    {
        var o = RuntimeHelpers.GetUninitializedObject(type);
        foreach (var f in type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            if (!f.FieldType.IsValueType && f.GetValue(o) is null && Empty(f.FieldType) is { } value) f.SetValue(o, value);
        return o;
    }

    private static object? Empty(Type t)
    {
        if (t == typeof(SimConnectConsumer) || t == typeof(SimConnectProducer)) return Bare(t);
        if (t == typeof(SimConnectConsumer[])) return new[] { (SimConnectConsumer)Bare(typeof(SimConnectConsumer)) };
        if (t == typeof(Lock)) return new Lock();
        if (t.IsArray) return Array.CreateInstance(t.GetElementType()!, 0);
        if (!t.IsGenericType) return t.GetConstructor(Type.EmptyTypes) is not null && t != typeof(CancellationTokenSource) && !t.IsAbstract ? Activator.CreateInstance(t) : null;
        var open = t.GetGenericTypeDefinition();
        var arg = t.GetGenericArguments();
        if (open == typeof(IReadOnlyDictionary<,>)) return Activator.CreateInstance(typeof(Dictionary<,>).MakeGenericType(arg));
        if (open == typeof(IReadOnlySet<>)) return Activator.CreateInstance(typeof(HashSet<>).MakeGenericType(arg));
        if (open == typeof(IReadOnlyList<>) || open == typeof(IReadOnlyCollection<>)) return Array.CreateInstance(arg[0], 0);
        if (open == typeof(IObservable<>)) return typeof(Observable).GetMethods().First(m => m.Name == "Never" && m.GetParameters().Length == 0).MakeGenericMethod(arg).Invoke(null, null);
        if (open == typeof(BehaviorSubject<>)) return Activator.CreateInstance(t, arg[0].IsValueType ? Activator.CreateInstance(arg[0]) : null);
        if (open == typeof(Channel<>)) return typeof(Channel).GetMethods().First(m => m.Name == "CreateUnbounded" && m.GetParameters().Length == 0).MakeGenericMethod(arg).Invoke(null, null);
        return t.GetConstructor(Type.EmptyTypes) is not null ? Activator.CreateInstance(t) : null;
    }
}

[Collection("Definitions folder")]
public class CrewTests : IDisposable
{
    private const string Thr = "L:CREWTEST_THROTTLE_1", Trim = "L:CREWTEST_TRIM", Pump = "L:CREWTEST_FUEL_PUMP", Vor = "L:CREWTEST_VOR_KNOB", Odd = "L:CREWTEST_ODD";
    private readonly List<CrewPc> _pcs = [];
    // Next to the real profiles, not among them: another test loads every one it finds there.
    private static readonly string Folder = Path.Combine(AppContext.BaseDirectory, "crew-test");

    public void Dispose()
    {
        foreach (var pc in _pcs) pc.Dispose();
    }

    private Definitions Profile(bool split = true)
    {
        Directory.CreateDirectory(Folder);
        var name = split ? "divided" : "undivided";
        File.WriteAllText(Path.Combine(Folder, name + ".yaml"), $"""
            master:
              - get: {Trim}
            {(split ? "engine:" : "")}
              - get: {Thr}
            shared:
              - get: {Pump}
              - get: {Vor}
              - get: {Odd}
                area: fuel
            """);
        return Definitions.Load($"../crew-test/{name}");
    }

    private CrewPc Pc(string id, CrewPost role = CrewPost.Pilot, string seat = "cpt", bool split = true)
    {
        var pc = new CrewPc(id, role, Profile(split), seat);
        _pcs.Add(pc);
        return pc;
    }

    // As the window does it: whoever joins gives control away first.
    private void Board(CrewPc pc, params CrewPc[] others)
    {
        pc.Crew.Join();
        pc.Master.Join();
        foreach (var o in others) CrewNet.Join(pc.Net, o.Net);
        Wait(() => pc.Crew.FlightHolder != pc.Net.Id && pc.Crew.Others.Count == others.Length);
        Thread.Sleep(250);
    }

    private (CrewPc Cpt, CrewPc Fo, CrewPc Eng) Three(bool split = true)
    {
        var cpt = Pc("cap", split: split);
        var fo = Pc("fo", seat: "fo", split: split);
        var eng = Pc("eng", CrewPost.Engineer, split: split);
        Board(fo, cpt);
        Board(eng, cpt, fo);
        Agree(_pcs, p => p.Crew.RoleOf("eng") == CrewPost.Engineer && p.Crew.RoleOf("fo") == CrewPost.Pilot);
        return (cpt, fo, eng);
    }

    private static void Wait(Func<bool> until, int ms = 4000)
    {
        for (var t = 0; t < ms; t += 20) { if (until()) return; Thread.Sleep(20); }
        Assert.True(until());
    }
    private static void Agree(IEnumerable<CrewPc> pcs, Func<CrewPc, bool> what) => Wait(() => pcs.All(what));
    private static string Who(CrewPc p) => $"{p.Crew.FlightHolder}/{p.Crew.EngineHolder}";

    [Fact]
    public void TheEngineerTakesTheThrottlesAndThePilotKeepsFlying()
    {
        var (cpt, fo, eng) = Three();
        cpt[Thr] = 20; Agree(_pcs, p => p[Thr] == 20);
        eng.Crew.TakeEngine();
        Agree(_pcs, p => Who(p) == "cap/eng");

        eng[Thr] = 70; Agree(_pcs, p => p[Thr] == 70);
        cpt[Trim] = 5; Agree(_pcs, p => p[Trim] == 5);

        // The captain's own lever moves: nobody else's does.
        cpt[Thr] = 10; Thread.Sleep(400);
        Assert.Equal(70, eng[Thr]); Assert.Equal(70, fo[Thr]);
        // And the engineer's trim wheel isn't the captain's.
        eng[Trim] = 9; Thread.Sleep(400);
        Assert.Equal(5, cpt[Trim]);
        // The engineer's next movement puts the captain's lever right.
        eng[Thr] = 75; Agree(_pcs, p => p[Thr] == 75);
    }

    [Fact]
    public void TheEnginesStayWhereTheyAreWhenTheFlightControlsChangeHands()
    {
        var (cpt, fo, eng) = Three();
        eng.Crew.TakeEngine(); Agree(_pcs, p => Who(p) == "cap/eng");
        fo.Crew.TakeFlight(); Agree(_pcs, p => Who(p) == "fo/eng");
        fo.Crew.GiveFlight("cap"); Agree(_pcs, p => Who(p) == "cap/eng");
        eng.Crew.GiveEngine("fo"); Agree(_pcs, p => Who(p) == "cap/fo");
        fo[Thr] = 33; Agree(_pcs, p => p[Thr] == 33);
        cpt.Crew.TakeAll(); Agree(_pcs, p => Who(p) == "cap/cap");
        // Undivided again: they go with the flight controls.
        fo.Crew.TakeAll(); Agree(_pcs, p => Who(p) == "fo/fo");
    }

    [Fact]
    public void TakingOnlyTheFlightControlsLeavesTheEnginesWithThePilotWhoHadBoth()
    {
        var (cpt, fo, _) = Three();
        fo.Crew.TakeFlight();
        Agree(_pcs, p => Who(p) == "fo/cap");
        cpt[Thr] = 60; fo[Trim] = 3;
        Agree(_pcs, p => p[Thr] == 60 && p[Trim] == 3);
    }

    [Fact]
    public void WhoComesLaterHearsWhoHasWhatAndWhoMayWhat()
    {
        var cpt = Pc("cap");
        var eng = Pc("eng", CrewPost.Engineer);
        Board(eng, cpt);
        eng.Crew.TakeEngine();
        cpt.Crew.SetAccess(CrewPost.Navigator, CrewArea.Fuel, true);
        Agree(_pcs, p => p.Crew.EngineHolder == "eng");
        var nav = Pc("nav", CrewPost.Navigator);
        var radio = Pc("rad", CrewPost.Radio);
        Board(nav, cpt, eng);
        Board(radio, cpt, eng, nav);
        Agree(_pcs, p => Who(p) == "cap/eng" && p.Crew.Access.Of(CrewPost.Navigator).HasFlag(CrewArea.Fuel));
        nav[Pump] = 1; Agree(_pcs, p => p[Pump] == 1);
        eng[Thr] = 44; Agree(_pcs, p => p[Thr] == 44);
    }

    [Fact]
    public void WhoComesInTheMomentAnotherLeavesHearsWhoFliesToo()
    {
        var cpt = Pc("cap"); var fo = Pc("fo", seat: "fo"); var eng = Pc("eng", CrewPost.Engineer);
        Board(fo, cpt);
        eng.Crew.Join(); eng.Master.Join();
        CrewNet.Swap(cpt.Net, fo.Net, eng.Net);
        Agree([cpt, eng], p => Who(p) == "cap/cap");
    }

    [Fact]
    public void ThePilotHasTheEnginesAtOnceWhenTheEngineerIsGone()
    {
        var (cpt, fo, eng) = Three();
        eng.Crew.TakeEngine(); Agree(_pcs, p => Who(p) == "cap/eng");
        eng.Net.Disconnect();
        Agree([cpt, fo], p => Who(p) == "cap/cap");
        cpt[Thr] = 12; Agree([cpt, fo], p => p[Thr] == 12);
        // A short interruption: the engineer has them again.
        CrewNet.Join(eng.Net, cpt.Net); CrewNet.Join(eng.Net, fo.Net);
        Agree(_pcs, p => Who(p) == "cap/eng");
    }

    [Fact]
    public void ASwitchThatIsNotTheirsGoesBackAndIsSaidOnce()
    {
        var (cpt, fo, eng) = Three();
        var nav = Pc("nav", CrewPost.Navigator);
        Board(nav, cpt, fo, eng);
        cpt[Pump] = 1; Agree(_pcs, p => p[Pump] == 1);
        // The filter for echoes is one per program, so here the four share it and send a value once too often.
        Thread.Sleep(500);
        nav[Pump] = 0;
        Thread.Sleep(600);
        Assert.Equal(1, cpt[Pump]);
        Wait(() => nav[Pump] == 1);
        Assert.Single(nav.Said, t => t.StartsWith("Fuel"));
        // area: in the profile counts.
        nav[Odd] = 1; Wait(() => nav[Odd] == 0);
        Assert.Equal(0, cpt[Odd]);
        Assert.Single(nav.Said, t => t.StartsWith("Fuel"));
        // Theirs, and the engineer's pumps.
        nav[Vor] = 3; eng[Pump] = 0;
        Agree(_pcs, p => p[Vor] == 3 && p[Pump] == 0);
        // And what comes from the others is never undone.
        Thread.Sleep(2000);
        Assert.All(_pcs, p => Assert.Equal(0, p[Pump]));
    }

    [Fact]
    public void TheCaptainTicksAndEverybodyFollows()
    {
        var (cpt, fo, eng) = Three();
        Assert.False(eng.Crew.MayEdit); Assert.False(fo.Crew.MayEdit); Assert.True(cpt.Crew.MayEdit);
        eng.Crew.SetAccess(CrewPost.Engineer, CrewArea.Yoke, true);      // not theirs to change
        Thread.Sleep(200);
        Assert.False(cpt.Crew.Access.Of(CrewPost.Engineer).HasFlag(CrewArea.Yoke));

        cpt.Crew.SetAccess(CrewPost.Engineer, CrewArea.Fuel, false);
        Agree(_pcs, p => !p.Crew.Access.Of(CrewPost.Engineer).HasFlag(CrewArea.Fuel));
        eng[Pump] = 1; Wait(() => eng[Pump] == 0);
        Assert.Equal(0, cpt[Pump]);

        // One person, whatever the role says: this engineer has the pumps, this first officer only flies.
        cpt.Crew.SetAccess("eng", CrewArea.Fuel, true);
        cpt.Crew.SetAccess("fo", CrewArea.Engines, false);
        Agree(_pcs, p => p.Crew.Has("eng", CrewArea.Fuel) && !p.Crew.Has("fo", CrewArea.Engines) && p.Crew.Has("fo", CrewArea.Yoke));
        eng[Pump] = 1; Agree(_pcs, p => p[Pump] == 1);
        fo.Crew.TakeEngine(); Thread.Sleep(200);
        Assert.Equal("cap/cap", Who(cpt));
        Assert.Contains(fo.Said, t => t.Contains("engines"));
        // Kept for the next flight: the role's, not the person's.
        Assert.Empty(cpt.Settings.Access!.People);
        Assert.False(cpt.Settings.Access!.Engineer.HasFlag(CrewArea.Fuel));
    }

    [Fact]
    public void WhoBecomesAnObserverHandsControlToAPilot()
    {
        var (cpt, fo, eng) = Three();
        cpt.Crew.TakeAll();
        Agree([cpt, fo, eng], p => p.Crew.FlightHolder == "cap");
        cpt.Settings.Role = CrewPost.Observer;
        cpt.Crew.RoleChanged(); cpt.Check.SeatChanged();
        Agree([cpt, fo, eng], p => p.Crew.FlightHolder == "fo" && p.Crew.EngineHolder == "fo" && p.Crew.RoleOf("cap") == CrewPost.Observer);
        Assert.False(cpt.Master.IsMaster); Assert.True(fo.Master.IsMaster);
    }

    [Fact]
    public void AnObserverWhoMadeTheSessionIsToldToLetAPilotTakeControl()
    {
        var obs = Pc("obs", CrewPost.Observer);
        obs.Crew.TakeAll();
        var cpt = Pc("cpt");
        Board(cpt, obs);
        Wait(() => obs.Said.Any(s => s.Contains("still have control")));
        Assert.True(obs.Crew.HasFlight);      // not pushed onto somebody whose aircraft is still elsewhere
        cpt.Crew.TakeAll();
        Agree([obs, cpt], p => p.Crew.FlightHolder == "cpt");
    }

    [Fact]
    public void WhatAnObserverTouchesReachesNobody()
    {
        var (cpt, fo, eng) = Three();
        var obs = Pc("obs", CrewPost.Observer);
        Board(obs, cpt, fo, eng);
        Agree([cpt, fo, eng], p => p.Crew.RoleOf("obs") == CrewPost.Observer);
        Thread.Sleep(500);
        obs[Pump] = 1; obs[Vor] = 1; obs[Thr] = 50; obs[Trim] = 7;
        Thread.Sleep(600);
        Assert.All(new[] { cpt, fo, eng }, p => Assert.Equal((0, 0, 0, 0), (p[Pump], p[Vor], p[Thr], p[Trim])));
        obs.Crew.TakeAll(); obs.Crew.TakeEngine();
        Assert.False(obs.Crew.HasFlight); Assert.False(obs.Crew.HasEngine);
        // And they still see what the others do.
        eng[Pump] = 1;
        Wait(() => cpt[Pump] == 1 && fo[Pump] == 1 && obs[Pump] == 1);
    }

    [Fact]
    public void EveryPcAgreesOnWhoMayTalkToAtc()
    {
        var (cpt, fo, eng) = Three();
        var radio = Pc("rad", CrewPost.Radio);
        Board(radio, cpt, fo, eng);
        Agree(_pcs, p => p.Crew.May("rad", CrewArea.Atc) && p.Crew.May("fo", CrewArea.Atc) && !p.Crew.May("eng", CrewArea.Atc));
        cpt.Crew.SetAccess("eng", CrewArea.Atc, true);
        cpt.Crew.SetAccess(CrewPost.Radio, CrewArea.Atc, false);
        Agree(_pcs, p => p.Crew.May("eng", CrewArea.Atc) && !p.Crew.May("rad", CrewArea.Atc));
        // Only the engineer and the radio operator left, and only one of them is ticked.
        cpt.Net.Disconnect(); fo.Net.Disconnect();
        Agree([eng, radio], p => p.Crew.May("eng", CrewArea.Atc) && !p.Crew.May("rad", CrewArea.Atc));
        eng.Net.Disconnect();
        Wait(() => radio.Crew.May("rad", CrewArea.Atc));
    }

    [Fact]
    public void UntickedEnginesGoBackToThePilotInControl()
    {
        var (cpt, _, eng) = Three();
        eng.Crew.TakeEngine(); Agree(_pcs, p => Who(p) == "cap/eng");
        cpt.Crew.SetAccess(CrewPost.Engineer, CrewArea.Engines, false);
        Agree(_pcs, p => Who(p) == "cap/cap");
    }

    [Fact]
    public void OnlyAPilotTakesTheFlightControlsUnlessNoneIsLeft()
    {
        var (cpt, fo, eng) = Three();
        eng.Crew.TakeAll(); eng.Crew.TakeFlight(); Thread.Sleep(200);
        Agree(_pcs, p => Who(p) == "cap/cap");
        Assert.NotEmpty(eng.Said);
        // The key in the sim asks the same question.
        eng.Master.Pressed(); Thread.Sleep(200);
        Agree(_pcs, p => Who(p) == "cap/cap");
        cpt.Net.Disconnect(); fo.Net.Disconnect();
        Wait(() => eng.Crew.MayFly);
        eng.Crew.TakeAll(); Wait(() => eng.Crew.HasFlight);
    }

    [Fact]
    public void TwoWhoTakeTheEnginesAtOnceEndUpWithOneAnswer()
    {
        var (_, fo, eng) = Three();
        for (var i = 0; i < 20; i++)
        {
            Parallel.Invoke(() => eng.Crew.TakeEngine(), () => fo.Crew.TakeEngine());
            Thread.Sleep(120);
            Agree(_pcs, p => p.Crew.EngineHolder == _pcs[0].Crew.EngineHolder);
            Assert.Equal(1, _pcs.Count(p => p.Crew.HasEngine));
            _pcs[0].Crew.TakeAll(); Agree(_pcs, p => Who(p) == "cap/cap");
        }
    }

    [Fact]
    public void AnAircraftWithoutEngineLinesWorksAsBefore()
    {
        var (cpt, fo, eng) = Three(split: false);
        Assert.False(cpt.Crew.Split);
        eng.Crew.TakeEngine(); Thread.Sleep(200);
        cpt[Thr] = 20; Agree(_pcs, p => p[Thr] == 20);
        fo.Crew.TakeFlight(); Agree(_pcs, p => Who(p) == "fo/fo");
        fo[Thr] = 30; Agree(_pcs, p => p[Thr] == 30);
        cpt[Thr] = 40; Thread.Sleep(300);
        Assert.Equal(30, fo[Thr]);
    }

    [Fact]
    public void TwoEngineersAreFineTwoCaptainsAreNot()
    {
        var cpt = Pc("cap"); var a = Pc("e1", CrewPost.Engineer); var b = Pc("e2", CrewPost.Engineer);
        Board(a, cpt); Board(b, cpt, a);
        Thread.Sleep(500);
        Assert.All(_pcs, p => Assert.Equal("", p.Check.Problem));
        b.Settings.Role = CrewPost.Pilot; b.Check.SeatChanged(); b.Crew.RoleChanged();
        Wait(() => cpt.Check.Problem.Length > 0 && b.Check.Problem.Length > 0);
        Assert.Equal("", a.Check.Problem);
    }

    [Fact]
    public void APassengerIsNoCrew()
    {
        var eng = Pc("eng", CrewPost.Engineer);
        var pax = Pc("pax");
        Board(pax, eng);
        Agree(_pcs, p => p.Crew.RoleOf("eng") == CrewPost.Engineer && p.Crew.Others.Count == 1);
        Assert.False(eng.Crew.MayFly);      // a pilot is aboard
        pax.Net.Ride(true);
        // Nobody else in the cockpit: the engineer may do everything, and there is nobody to hand anything to.
        Wait(() => eng.Crew.MayFly && eng.Crew.Others.Count == 0);
        Assert.False(eng.Crew.MayGiveEngine("pax") || eng.Crew.MayGiveFlight("pax"));
        pax.Crew.TakeAll(); pax.Crew.TakeEngine(); Thread.Sleep(200);
        Assert.Equal("eng/eng", Who(eng));
        // What they touch stays with them, and isn't called somebody else's.
        pax.Said.Clear();
        pax[Pump] = 1; Thread.Sleep(300);
        Assert.Equal(0, eng[Pump]);
        Assert.Empty(pax.Said);
    }

    [Fact]
    public void WhoTakesAPassengerSeatLeavesTheEnginesAndComesBackAsWhatTheyWere()
    {
        var (_, _, eng) = Three();
        eng.Crew.TakeEngine(); Agree(_pcs, p => Who(p) == "cap/eng");
        eng.Crew.StandUp();
        eng.Net.Ride(true);
        Agree(_pcs, p => Who(p) == "cap/cap");
        Wait(() => _pcs[0].Crew.Others.Count == 1);
        eng.Net.Ride(false);
        Wait(() => _pcs[0].Crew.Others.Count == 2);
        Assert.Equal(CrewPost.Engineer, _pcs[0].Crew.RoleOf("eng"));
    }

    [Fact]
    public void ThePositionGoesToAPilotFirst()
    {
        Assert.Equal("m", Crew.Next([("a", "engineer"), ("m", "fo"), ("z", "cpt")]));
        Assert.Equal("a", Crew.Next([("b", "radio"), ("a", "engineer")]));
        Assert.Equal("a", Crew.Next([("b", "cpt"), ("a", null)]));      // not heard yet: a pilot
    }

    [Theory]
    [InlineData("L:dc6_107_obj", "FUEL BOOST PUMP TANK 1", CrewArea.Fuel)]
    [InlineData("A:GENERAL ENG MIXTURE LEVER POSITION:1", null, CrewArea.Engines)]
    [InlineData("A:COM ACTIVE FREQUENCY:1", null, CrewArea.Radios)]
    [InlineData("A:NAV ACTIVE FREQUENCY:1", null, CrewArea.Navigation)]
    [InlineData("A:BRAKE PARKING POSITION", null, CrewArea.Yoke)]
    [InlineData("A:FLAPS HANDLE INDEX", null, CrewArea.Flight)]
    [InlineData("L:PCP_SPEED_BRAKE_LEVER", null, CrewArea.Flight)]
    [InlineData("L:OVHD_AntiIceEng1", null, CrewArea.Systems)]
    [InlineData("L:SWITCH_NAV_LIGHTS", null, CrewArea.Lights)]
    [InlineData("L:CIGARETTE_HOLDER", null, CrewArea.Other)]
    public void AControlsNameSaysWhoseItIs(string name, string? comment, CrewArea area) => Assert.Equal(area, CrewAreas.Of(name, comment));

    [Theory]
    [InlineData("PMDG DC-6", 8)]
    [InlineData("TU154M_NATIVE", 4)]
    [InlineData("FSS_Boeing_727_100", 3)]
    [InlineData("FSS_Boeing_727_200F", 3)]
    [InlineData("inibuilds-l1011", 3)]
    [InlineData("bluemesh_latecoere_631", 6)]
    [InlineData("PMDG 737-800", 0)]
    public void TheseAircraftHaveEnginesOfTheirOwn(string profile, int lines)
    {
        var d = Definitions.Load(profile);
        Assert.Equal(lines, d.Count(x => x.Engine));
        Assert.All(d.Where(x => x.Engine), x => { Assert.False(x.Shared); Assert.Equal(CrewArea.Engines, x.Area); });
    }
}

namespace FsCopilot.Tests;

using System.Collections.Concurrent;
using System.Reactive.Subjects;
using System.Reflection;
using System.Runtime.CompilerServices;
using FsCopilot.Connection;
using FsCopilot.Simulation;
using Xunit;

// Time, weather, traffic and CPDLC when a sim restarts, a pilot leaves, or somebody joins from the menu. Without a sim: where a
// class connects to one when it's made, only the parts a test needs are filled in.
public class SessionTests
{
    private const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Instance;
    private static T Bare<T>(params (string Field, object Value)[] set) where T : class
    {
        var made = (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
        foreach (var (field, value) in set) typeof(T).GetField(field, Hidden)!.SetValue(made, value);
        return made;
    }
    private static object? Call(object on, string method, params object[] args) => on.GetType().GetMethod(method, Hidden)!.Invoke(on, args);
    private static object? Get(object on, string field) => on.GetType().GetField(field, Hidden)!.GetValue(on);
    private static void Set(object on, string field, object value) => on.GetType().GetField(field, Hidden)!.SetValue(on, value);
    private static object Packet(Type of, string name, params object[] args) =>
        Activator.CreateInstance(of.GetNestedType(name, BindingFlags.NonPublic)!, args)!;

    [Fact]
    public void The_same_aircraft_is_announced_again_after_the_sim_restarted()
    {
        var sim = Bare<SimConnectConsumer>(("_connected", new BehaviorSubject<bool>(true)), ("_aircraft", new BehaviorSubject<string?>(null)));
        var seen = new List<string>();
        using var _ = sim.Aircraft.Subscribe(seen.Add);
        const string path = @"SimObjects\Airplanes\A350\aircraft.cfg";
        Call(sim, "PushAircraft", path);
        Call(sim, "PushAircraft", path);
        Assert.Equal(["A350"], seen);
        Call(sim, "Lost");
        Call(sim, "PushAircraft", path);
        Assert.Equal(["A350", "A350"], seen);
    }

    [Theory]
    [InlineData(true, true)]     // left on purpose: whoever joins next follows this PC
    [InlineData(false, false)]   // lost: the other pilot is still the host when the link is back
    public void A_follower_is_the_host_once_the_other_pilot_left(bool onPurpose, bool host)
    {
        var env = Bare<EnvironmentSync>(("_log", new ReplaySubject<EnvironmentSync.SyncLogEntry>(50)),
            ("_peerLeftAt", onPurpose ? DateTime.UtcNow : DateTime.MinValue));
        Assert.False(env.IsHost);
        Call(env, "OnPeersChanged", (1, 1), (0, 0));
        Assert.Equal(host, env.IsHost);
    }

    [Fact]
    public void Joined_from_the_menu_the_weather_waits_for_the_cockpit()
    {
        var weather = Bare<WeatherSync>(("_settings", new Settings()), ("_lock", new Lock()));
        Call(weather, "OnHostWeather", Packet(typeof(WeatherSync), "WeatherState", "Few clouds", false));
        Assert.Null(Get(weather, "_selecting"));          // no try that fails and counts
        Assert.NotNull(Get(weather, "_hostPreset"));      // kept for when the cockpit is there
    }

    [Theory]
    [InlineData(-1L)]
    [InlineData(0L)]
    [InlineData(long.MaxValue)]
    public void A_time_that_is_no_date_is_dropped(long ticks)
    {
        Assert.Throws<InvalidDataException>(() => ReadTime(ticks));
        ReadTime(new DateTime(2026, 7, 1).Ticks);
    }

    private static void ReadTime(long ticks)
    {
        var codec = typeof(EnvironmentSync).GetNestedType("TimeState", BindingFlags.NonPublic)!.GetNestedType("Codec")!;
        using var read = new BinaryReader(new MemoryStream([.. BitConverter.GetBytes(ticks), 0]));
        try { codec.GetMethod("Decode")!.Invoke(Activator.CreateInstance(codec), [read]); }
        catch (TargetInvocationException e) { throw e.InnerException!; }
    }

    [Theory]
    [InlineData(179.999, -179.999)]
    [InlineData(-179.999, 179.999)]
    public void Traffic_crosses_the_180_meridian_the_short_way(double from, double to)
    {
        var track = new TrafficInterpolator();
        track.Push(1000, new TrafficState { Lon = from });
        track.Push(1500, new TrafficState { Lon = to });
        var seen = 0;
        for (var now = 1000L; now < 3000; now += 30)
            if (track.TryRender(now, out var at)) { seen++; Assert.InRange(Math.Abs(at.Lon), 179.99, 180); }
        Assert.True(seen > 5);
    }

    [Fact]
    public void Cpdlc_turned_off_tells_the_other_pilot()
    {
        var net = new PretendNet { Other = new PretendNet() };
        using var share = new ShareSwitch("ME", net);
        using var cpdlc = new CpdlcSync(net, share, new Settings { CpdlcShare = false });
        Set(cpdlc, "_localBeyond", true);   // it was on, with BeyondATC here
        lock (net.Sent) net.Sent.Clear();
        Call(cpdlc, "Check");
        lock (net.Sent) Assert.Contains(net.Sent, p => p.Contains("CpdlcHello") && p.Contains("HasBeyondAtc = False"));
    }

    [Fact]
    public void One_cpdlc_check_at_a_time()
    {
        var net = new PretendNet { Other = new PretendNet() };
        using var share = new ShareSwitch("ME", net);
        using var cpdlc = new CpdlcSync(net, share, new Settings { CpdlcShare = false });
        Set(cpdlc, "_localBeyond", true);
        Set(cpdlc, "_checking", 1);         // one still waits for the pilot's answer about the certificate
        Call(cpdlc, "Check");
        Assert.True((bool)Get(cpdlc, "_localBeyond")!);
    }

    [Fact]
    public void Still_loading_right_after_the_aircraft_and_without_a_sim()
    {
        EnvironmentSync Env(bool aircraft, DateTime loaded) => Bare<EnvironmentSync>(("_hasAircraft", aircraft), ("_aircraftLoadedAt", loaded));
        Assert.True(Env(true, DateTime.UtcNow).Loading);
        Assert.True(Env(false, DateTime.MinValue).Loading);
        Assert.False(Env(true, DateTime.UtcNow.AddSeconds(-20)).Loading);
    }

    [Theory]
    [InlineData(false, true, false)]   // joined, and the aircraft just loaded: its empty cabin isn't for the other pilot
    [InlineData(false, false, true)]
    [InlineData(true, true, true)]     // the pilot in control's always go
    public void Weights_an_aircraft_starts_with_stay_here(bool inControl, bool loading, bool sent)
    {
        var net = new PretendNet { Other = new PretendNet() };
        var env = Bare<EnvironmentSync>(("_hasAircraft", true), ("_peerCount", 1), ("_aircraftLoadedAt", loading ? DateTime.UtcNow : DateTime.MinValue));
        var state = Bare<AircraftStateSync>(("_net", net), ("_env", env),
            ("_master", Bare<MasterSwitch>(("_master", new BehaviorSubject<bool>(inControl)))),
            ("_coordinator", States()));
        var type = typeof(AircraftStateSync).GetNestedType("Item", BindingFlags.NonPublic)!;
        object Kind(string e, string v) => Enum.Parse(typeof(AircraftStateSync).GetNestedType(e, BindingFlags.NonPublic)!, v);
        var item = Activator.CreateInstance(type, "A:PAYLOAD STATION WEIGHT:1", "Pounds", Kind("Mode", "Shared"), .5, Kind("Kind", "Value"), "payload station 1", 0)!;
        Call(state, "OnLocalValue", item, 170.0);
        Call(state, "OnLocalValue", item, 0.0);
        lock (net.Sent) Assert.Equal(sent, net.Sent.Count > 0);
    }

    private static Coordinator States()
    {
        var made = Bare<Coordinator>();
        var states = typeof(Coordinator).GetField("_states", Hidden)!;
        states.SetValue(made, Activator.CreateInstance(states.FieldType));
        return made;
    }
}

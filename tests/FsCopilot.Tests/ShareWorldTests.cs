namespace FsCopilot.Tests;

using System.Reactive.Linq;
using FsCopilot.Connection;
using FsCopilot.Simulation;
using Xunit;
using Xunit.Abstractions;

// Weather, time and pause can each be turned off (Main tab).
public class ShareWorldTests(ITestOutputHelper output)
{
    [Fact]
    public void On_until_turned_off()
    {
        var old = System.Text.Json.JsonSerializer.Deserialize<Settings>("{\"gsxShare\":true}")!;   // a file from before the switches
        Assert.True(old is { WeatherShare: true, TimeShare: true, PauseShare: true });
    }

    // FSC_WORLD=1, in the running sim: a pretend host pauses, moves the clock and picks a weather. Everything is
    // put back.
    [Fact]
    public void Turned_off_the_other_pilot_changes_nothing()
    {
        if (Environment.GetEnvironmentVariable("FSC_WORLD") != "1") return;
        using var sim = new SimClient("FSC world test");
        var net = new PretendNet { Other = new PretendNet() };
        using var settings = new Settings();
        using var env = new EnvironmentSync(sim, net, settings);
        using var weather = new WeatherSync(sim, net, env, settings);
        double zulu = -1; uint flags = 0; string? preset = null; var live = false; var asked = new List<string>();
        using var a = sim.Stream("A:ZULU TIME", "Seconds").Subscribe(v => zulu = Convert.ToDouble(v));
        using var b = sim.SystemEvent("Pause_EX1").Subscribe(f => flags = f);
        using var c = sim.BusMessages("wx").Subscribe(m =>
        {
            if (m.TryGetProperty("op", out var op) && op.GetString() == "state" && m.TryGetProperty("name", out var n)) { preset = n.GetString(); live = m.TryGetProperty("live", out var l) && l.GetBoolean(); }
        });
        using var d = env.Log.Subscribe(e => { lock (asked) asked.Add(e.Message); });
        int Said(string what) { lock (asked) return asked.Count(m => m.Contains(what)); }
        object Packet(Type of, string name, params object[] args) =>
            Activator.CreateInstance(of.GetNestedType(name, System.Reflection.BindingFlags.NonPublic)!, args)!;
        void Host(object packet) => typeof(PretendNet).GetField("_in", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .GetValue(net)!.GetType().GetMethod("OnNext")!.Invoke(typeof(PretendNet).GetField("_in", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(net), [packet]);
        void Pause(bool on) => Host(Packet(typeof(EnvironmentSync), "PauseState", on, (byte)(on ? 1 : 0)));
        void Clock(double plus) => Host(Packet(typeof(EnvironmentSync), "TimeState", DateTime.UtcNow.Date.AddSeconds(zulu + plus).Ticks, false));

        env.Join();
        Assert.True(SpinWait.SpinUntil(() => env.HasAircraft && zulu >= 0, 10000), "no aircraft");
        Thread.Sleep(1000);
        sim.SendBus("wx", w => w.WriteString("op", "get"));
        Thread.Sleep(1500);

        settings.PauseShare = settings.TimeShare = settings.WeatherShare = false;
        env.TimeSwitched(); weather.Switched();
        var before = zulu;
        Pause(true); Clock(600); Host(Packet(typeof(WeatherSync), "WeatherState", "a preset that is not here", false));
        Thread.Sleep(4500);
        output.WriteLine($"off: pause flags {flags}, clock moved {zulu - before:0.0} s in 4.5 s, weather asked {Said("weather")}, preset {preset ?? "?"} (live {live})");
        Assert.True((flags & 1) == 0 && zulu - before is > 0 and < 60);
        Assert.Equal(0, Said("weather"));

        settings.PauseShare = true;
        Pause(true); Thread.Sleep(1500); var paused = flags;
        Pause(false); Thread.Sleep(1500);
        output.WriteLine($"pause on: flags {paused}, then {flags}");
        Assert.True((paused & 1) == 1 && (flags & 1) == 0);

        if (preset != null)
        {
            settings.WeatherShare = true; weather.Switched();
            Host(Packet(typeof(WeatherSync), "WeatherState", preset, live));
            Thread.Sleep(2000);
            output.WriteLine($"weather on: {Said("eather")} lines: {string.Join(" | ", asked.Where(m => m.Contains("eather")))}");
            Assert.True(Said("Host weather is") == 1);
        }
    }

    // FSC_WORLD=2 (3 for the weather alone), in the running sim, kept short: the switches on, both ways round. Two pauses of 3 s, the clock 90 s
    // ahead for a few seconds, a calm weather for a few seconds. Everything is put back.
    [Fact]
    public void Turned_on_both_pilots_share_them()
    {
        var ask = Environment.GetEnvironmentVariable("FSC_WORLD");   // 3: only the weather
        if (ask is not ("2" or "3")) return;
        const System.Reflection.BindingFlags hidden = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        using var sim = new SimClient("FSC world test 2");
        var net = new PretendNet { Other = new PretendNet() };
        using var settings = new Settings();
        settings.PauseShare = settings.TimeShare = settings.WeatherShare = true;
        using var env = new EnvironmentSync(sim, net, settings);
        using var weather = new WeatherSync(sim, net, env, settings);
        double zulu = -1; uint flags = 0; string? preset = null; var live = false; string? result = null; var said = new List<string>();
        using var a = sim.Stream("A:ZULU TIME", "Seconds").Subscribe(v => zulu = Convert.ToDouble(v));
        using var b = sim.SystemEvent("Pause_EX1").Subscribe(f => flags = f);
        using var c = sim.BusMessages("wx").Subscribe(m =>
        {
            var op = m.TryGetProperty("op", out var o) ? o.GetString() : null;
            if (op == "state" && m.TryGetProperty("name", out var n)) { preset = n.GetString(); live = m.TryGetProperty("live", out var l) && l.ValueKind == System.Text.Json.JsonValueKind.True; }
            if (op == "result" && m.TryGetProperty("what", out var w) && w.GetString() == "select") result = m.GetRawText();
        });
        using var d = env.Log.Subscribe(e => { lock (said) said.Add(e.Message); output.WriteLine($"{DateTime.Now:HH:mm:ss} app: {e.Message}"); });
        object Packet(Type of, string name, params object[] args) => Activator.CreateInstance(of.GetNestedType(name, System.Reflection.BindingFlags.NonPublic)!, args)!;
        void Other(object packet) { var f = typeof(PretendNet).GetField("_in", hidden)!.GetValue(net)!; f.GetType().GetMethod("OnNext")!.Invoke(f, [packet]); }
        void Clock(double at) => Other(Packet(typeof(EnvironmentSync), "TimeState", DateTime.UtcNow.Date.AddSeconds(at).Ticks, false));
        void Sky(string name, bool isLive) => Other(Packet(typeof(WeatherSync), "WeatherState", name, isLive));
        void Get() { preset = null; sim.SendBus("wx", w => w.WriteString("op", "get")); SpinWait.SpinUntil(() => preset != null, 5000); }
        string SentLast(string what) { lock (net.Sent) return net.Sent.LastOrDefault(x => x.Contains(what)) ?? "nothing"; }
        bool Sent(string what) => SpinWait.SpinUntil(() => SentLast(what) != "nothing", 6000);
        void Forget() { lock (net.Sent) net.Sent.Clear(); }

        env.Join();
        Assert.True(SpinWait.SpinUntil(() => env.HasAircraft && zulu >= 0, 10000), "no aircraft");
        Thread.Sleep(1500); Get();
        var first = preset; var firstLive = live;
        output.WriteLine($"start: zulu {zulu:0} s, pause flags {flags}, weather {first} (live {firstLive})");
        Assert.True((flags & 1) == 0 && first != null, "paused already, or no weather");
        var ok = new Dictionary<string, bool>();
        try
        {
            if (ask == "2")
            {
            // 1. the other pilot pauses and resumes
            Other(Packet(typeof(EnvironmentSync), "PauseState", true, (byte)1));
            var on = SpinWait.SpinUntil(() => (flags & 1) == 1, 6000); Thread.Sleep(3000);
            Other(Packet(typeof(EnvironmentSync), "PauseState", false, (byte)0));
            ok["their pause pauses this sim"] = on;
            ok["their resume resumes it"] = SpinWait.SpinUntil(() => (flags & 1) == 0, 8000);

            // 2. this pilot pauses and resumes (the app only sends it to somebody)
            Thread.Sleep(4000); typeof(EnvironmentSync).GetField("_peerCount", hidden)!.SetValue(env, 1);
            typeof(EnvironmentSync).GetField("_aircraftLoadedAt", hidden)!.SetValue(env, DateTime.MinValue); Forget();
            sim.Trigger("PAUSE_SET", 1); ok["this pilot's pause is sent"] = Sent("PauseState { Paused = True"); Thread.Sleep(2500);
            sim.Trigger("PAUSE_SET", 0); ok["this pilot's resume is sent"] = Sent("PauseState { Paused = False"); Thread.Sleep(1000);

            // 3. the other pilot's clock is 90 s ahead, then right again
            var clock = System.Diagnostics.Stopwatch.StartNew(); var from = zulu;
            Clock(from + 90); var there = SpinWait.SpinUntil(() => Math.Abs(zulu - from - 90 - clock.Elapsed.TotalSeconds) < 5, 9000);
            output.WriteLine($"clock: {zulu - from - clock.Elapsed.TotalSeconds:+0.0;-0.0} s after theirs was 90 s ahead");
            ok["their clock is followed"] = there; Thread.Sleep(3500);
            Clock(from + clock.Elapsed.TotalSeconds);
            ok["the clock went back"] = SpinWait.SpinUntil(() => Math.Abs(zulu - from - clock.Elapsed.TotalSeconds) < 5, 9000);
            Thread.Sleep(3500); output.WriteLine($"clock: {zulu - from - clock.Elapsed.TotalSeconds:+0.0;-0.0} s from the start");

            }

            // 4. the other pilot has another weather, then the first one again
            string? calm = null;
            foreach (var name in (Environment.GetEnvironmentVariable("FSC_SKY") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                if (name == first) continue;
                result = null; weather.Reset(); Sky(name, false);
                SpinWait.SpinUntil(() => result != null, 12000);
                if (result?.Contains("\"ok\":true") == true) { calm = name; break; }
            }
            Get(); output.WriteLine($"weather: {preset} after theirs was {calm ?? "(no name found)"}");
            ok["their weather is followed"] = calm != null && preset == calm;
            if (calm != null)
            {
                Thread.Sleep(1000); result = null; Sky(first!, firstLive); SpinWait.SpinUntil(() => result != null, 12000); Get();
                ok["the weather went back"] = preset == first;
            }

            // 5. as the one who made the session: clock and weather are sent
            env.Leave(); typeof(EnvironmentSync).GetField("_peerCount", hidden)!.SetValue(env, 1); Forget();
            Other(Packet(typeof(EnvironmentSync), "TimeRequest", (byte)0)); Other(Packet(typeof(WeatherSync), "WeatherRequest", (byte)0));
            ok["this pilot's clock is sent"] = Sent("TimeState"); ok["this pilot's weather is sent"] = Sent("WeatherState");
            output.WriteLine($"sent: {SentLast("WeatherState")}");
        }
        finally
        {
            typeof(EnvironmentSync).GetField("_peerCount", hidden)!.SetValue(env, 0);
            if ((flags & 1) == 1) { sim.Trigger("PAUSE_SET", 0); Thread.Sleep(1500); }
            Get();
            if (preset != first) { sim.SendBus("wx", w => { w.WriteString("op", "select"); w.WriteString("name", first!); w.WriteBoolean("live", firstLive); }); Thread.Sleep(6000); Get(); }
            output.WriteLine($"end: zulu {zulu:0} s, pause flags {flags}, weather {preset} (live {live})");
            foreach (var x in ok) output.WriteLine($"{(x.Value ? "OK  " : "FAIL")} {x.Key}");
        }
        Assert.All(ok, x => Assert.True(x.Value, x.Key));
    }

    // What goes over the wire comes out the same.
    [Theory]
    [InlineData(typeof(EnvironmentSync), "TimeState", 639000000000000000L, true)]
    [InlineData(typeof(EnvironmentSync), "PauseState", true, (byte)3)]
    [InlineData(typeof(WeatherSync), "WeatherState", "TT:MENU.DATA_LIVE_WEATHER", true)]
    public void Packets_survive_the_trip(Type of, string name, object x, object y)
    {
        var type = of.GetNestedType(name, System.Reflection.BindingFlags.NonPublic)!;
        var codec = Activator.CreateInstance(type.GetNestedType("Codec")!)!;
        var packet = Activator.CreateInstance(type, x, y)!;
        var ms = new MemoryStream();
        codec.GetType().GetMethod("Encode")!.Invoke(codec, [packet, new BinaryWriter(ms)]);
        ms.Position = 0;
        Assert.Equal(packet, codec.GetType().GetMethod("Decode")!.Invoke(codec, [new BinaryReader(ms)]));
    }
}

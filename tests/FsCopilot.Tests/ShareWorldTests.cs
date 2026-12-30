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
}

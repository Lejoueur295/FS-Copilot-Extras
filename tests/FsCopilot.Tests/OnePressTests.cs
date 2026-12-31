namespace FsCopilot.Tests;

using System.Diagnostics;
using FsCopilot.Connection;

public class OnePressTests
{
    [Fact]
    public async Task PressesOnOnePanelGoOneAfterTheOther()
    {
        var sent = new List<(string, long)>(); var w = Stopwatch.StartNew();
        var p = new OnePress(x => { lock (sent) sent.Add((x, w.ElapsedMilliseconds)); });
        for (var i = 1; i < 5; i++) Assert.True(p.Take($"{i} (>L:VC_Lights_trigger_VAL)"));
        Assert.True(p.Take("9 (>L:VC_Other_trigger_VAL)"));
        Assert.True(p.Busy("7 (>L:VC_Lights_trigger_VAL)"));
        await Task.Delay(700);
        Assert.False(p.Busy("7 (>L:VC_Lights_trigger_VAL)"));
        var a = sent.Where(x => x.Item1.Contains("Lights")).ToList();
        Assert.Equal("1234", string.Concat(a.Select(x => x.Item1[0])));
        for (var i = 1; i < 4; i++) Assert.True(a[i].Item2 - a[i - 1].Item2 >= 45);
        Assert.True(sent.Single(x => x.Item1[0] == '9').Item2 < 60);
    }

    [Fact]
    public async Task WaitsUntilTheAircraftTookIt()
    {
        // what happens, in order. By the clock it failed now and then with all the other tests running beside it
        var seen = new List<string>();
        void See(string x) { lock (seen) seen.Add(x); }
        var panel = new System.Reactive.Subjects.BehaviorSubject<object>(0f);
        // a stutter: 500 ms before the aircraft reads it
        var p = new OnePress(x =>
        {
            See("press " + x[..1]);
            panel.OnNext(float.Parse(x[..1]));
            _ = Task.Run(async () => { await Task.Delay(500); See("took " + x[..1]); panel.OnNext(0f); });
        }, _ => panel);
        for (var i = 1; i < 4; i++) p.Take($"{i} (>L:VC_Lights_trigger_VAL)");
        for (var i = 0; i < 100; i++) { lock (seen) if (seen.Count == 6) break; await Task.Delay(50); }
        lock (seen) Assert.Equal(["press 1", "took 1", "press 2", "took 2", "press 3", "took 3"], seen);
    }

    [Theory]
    [InlineData("1 (>K:TOGGLE_NAV_LIGHTS)")]
    [InlineData("1 (>L:SOMETHING)")]
    [InlineData("")]
    public void TheRestGoesAsAlways(string x) => Assert.False(new OnePress(_ => { }).Take(x));
}

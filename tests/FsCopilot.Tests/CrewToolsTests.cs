using Settings = FsCopilot.Settings;
using System.Reactive.Subjects;
using System.Reflection;
using FsCopilot.Simulation;

/// <summary>Checklist, ready check and observer, with several pretend PCs and the real codecs. No simulator, no window.</summary>
public sealed class CrewToolsTests : IDisposable
{
    private sealed class One : IDisposable
    {
        public readonly string Id;
        public readonly CrewNet Net;
        public readonly Settings Settings = new();
        public readonly Crew Crew;
        public readonly CrewCheck Hello;
        public readonly Checklist List;
        public readonly ReadyCheck Ready;
        public readonly List<string> Said = [];
        public One(string id, CrewPost role)
        {
            Id = id; Net = CrewNet.Make(id);
            typeof(Settings).GetField("_pending", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(Settings, new Timer(_ => { }));
            Settings.Role = role; Settings.Seat = id == "cpt" ? "cpt" : "fo";
            Crew = new(Net, Settings, id, new BehaviorSubject<string?>("cpt"), () => { }, _ => { });
            Crew.Said += s => { lock (Said) Said.Add(s); };
            Hello = new(Net, Settings, id);
            List = new(Net, Crew, id);
            Ready = new(Net, Crew, id);
        }
        public bool Heard(string what) { lock (Said) return Said.Any(s => s.Contains(what)); }
        public void Dispose() { Ready.Dispose(); List.Dispose(); Hello.Dispose(); Crew.Dispose(); }
    }

    private const string Text = "// a note\n# Before start\nFuel ; ON ; Engineer\nBeacon ; ON\n# After start\nFlaps\n";
    private readonly List<One> _all = [];
    public void Dispose() { foreach (var o in _all) o.Dispose(); }

    private One Join(string id, CrewPost role = CrewPost.Pilot)
    {
        var one = new One(id, role);
        foreach (var o in _all) CrewNet.Join(one.Net, o.Net);
        _all.Add(one);
        one.Hello.SeatChanged();
        Wait(() => _all.All(a => _all.All(b => a == b || a.Crew.Others.Any(o => o.Id == b.Id) && a.Crew.RoleOf(b.Id) == b.Settings.Role)));
        return one;
    }

    private static void Wait(Func<bool> until)
    {
        for (var t = 0; t < 6000; t += 10) { if (until()) return; Thread.Sleep(10); }
        Assert.Fail("It never came to that.");
    }

    [Fact]
    public void AListIsReadAsWritten()
    {
        var s = Checklist.Parse(Text);
        Assert.Equal(["Before start", "After start"], s.Select(x => x.Name));
        Assert.Equal(new Checklist.Line(0, "Fuel", "ON", "Engineer"), s[0].Lines[0]);
        Assert.Equal(new Checklist.Line(2, "Flaps", "", ""), s[1].Lines[0]);
        Assert.Empty(Checklist.Parse("# Nothing\n\n// here"));
    }

    [Fact]
    public void TheListsThatComeWithTheAppAreFine()
    {
        var files = Checklist.Files();
        Assert.Equal(2, files.Count);
        foreach (var (name, path) in files)
        {
            var text = File.ReadAllText(path);
            Assert.True(text.Length < 16_000 && Checklist.Parse(text).Count >= 6, name);
            Assert.All(Checklist.Parse(text).SelectMany(s => s.Lines), l => Assert.NotEmpty(l.Value));
        }
    }

    [Fact]
    public void WhoeverTicksItIsTickedForEverybody()
    {
        One cpt = Join("cpt"), fo = Join("fo"), eng = Join("eng", CrewPost.Engineer);
        Assert.True(cpt.List.Choose("Test", Text));
        Wait(() => _all.All(o => o.List.Sections.Count == 2));
        eng.List.Tick(0, true); fo.List.Tick(1, true);       // at the same moment
        Wait(() => _all.All(o => o.List.TickedBy(0) == "eng" && o.List.TickedBy(1) == "fo"));
        Wait(() => _all.All(o => o.Heard("Before start checklist complete")));
        Assert.Equal("ENG", cpt.List.Who("eng")); Assert.Equal("you", eng.List.Who("eng"));
        cpt.List.Tick(0, false);
        Wait(() => _all.All(o => o.List.TickedBy(0) is null && o.List.TickedBy(1) == "fo"));
        fo.List.Again();
        Wait(() => _all.All(o => o.List.TickedBy(1) is null && o.List.Sections.Count == 2));
    }

    [Fact]
    public void WhoComesLaterSeesWhatIsTicked()
    {
        One cpt = Join("cpt"), fo = Join("fo");
        cpt.List.Choose("Test", Text); Wait(() => fo.List.Sections.Count == 2);
        fo.List.Tick(0, true); Wait(() => cpt.List.TickedBy(0) == "fo");
        var late = Join("nav", CrewPost.Navigator);
        Wait(() => late.List.Name == "Test" && late.List.TickedBy(0) == "fo");
        // Who ticked it leaves: it stays ticked.
        fo.Net.Disconnect();
        Assert.Equal("fo", late.List.TickedBy(0));
    }

    [Fact]
    public void TwoWhoChooseAListAtOnceEndWithTheSameOne()
    {
        for (var round = 0; round < 10; round++)
        {
            foreach (var o in _all) o.Dispose(); _all.Clear();
            One cpt = Join("cpt"), fo = Join("fo"), eng = Join("eng", CrewPost.Engineer);
            Parallel.Invoke(() => cpt.List.Choose("A", "# A\na"), () => fo.List.Choose("B", "# B\nb"));
            Wait(() => _all.All(o => o.List.Name.Length > 0) && _all.Select(o => o.List.Name).Distinct().Count() == 1);
            eng.List.Tick(0, true);
            Wait(() => _all.All(o => o.List.TickedBy(0) == "eng"));
        }
    }

    [Fact]
    public void EverybodyHearsWhenTheLastOneIsReady()
    {
        One cpt = Join("cpt"), fo = Join("fo"), eng = Join("eng", CrewPost.Engineer);
        cpt.Ready.Ask("pushback");
        Wait(() => fo.Heard("CPT asks: ready for pushback?") && eng.Heard("CPT asks"));
        fo.Ready.Answer(true);
        Wait(() => eng.Ready.Others.Any(o => o is ("FO", true)));
        Assert.DoesNotContain(_all, o => o.Ready.AllReady);
        eng.Ready.Answer(false);
        Wait(() => cpt.Heard("ENG isn't ready"));
        eng.Ready.Answer(true);
        Wait(() => _all.All(o => o.Ready.AllReady && o.Heard("Everybody is ready for pushback")));
        eng.Ready.Stop();
        Wait(() => _all.All(o => o.Ready.What == ""));
    }

    [Fact]
    public void AnObserverIsntWaitedForAndSomebodyWhoLeavesNeither()
    {
        One cpt = Join("cpt"), fo = Join("fo"), eng = Join("eng", CrewPost.Engineer), obs = Join("obs", CrewPost.Observer);
        cpt.Ready.Ask("taxi"); Wait(() => obs.Ready.What == "taxi");
        obs.Ready.Answer(true); obs.Ready.Stop(); obs.Ready.Ask("nonsense");
        fo.Ready.Answer(true);
        Wait(() => cpt.Ready.Others.Count(o => o.Ready == true) == 1);
        Assert.Equal("taxi", cpt.Ready.What); Assert.False(cpt.Ready.AllReady);
        eng.Net.Disconnect();
        Wait(() => cpt.Ready.AllReady && fo.Ready.AllReady && obs.Ready.AllReady);
    }

    [Fact]
    public void WhoJoinsDuringTheQuestionIsAskedToo()
    {
        One cpt = Join("cpt"), fo = Join("fo");
        cpt.Ready.Ask("pushback"); Wait(() => fo.Ready.What == "pushback");
        var nav = Join("nav", CrewPost.Navigator);
        Wait(() => nav.Ready.What == "pushback" && nav.Ready.Others.Any(o => o is ("CPT", true)));
        fo.Ready.Answer(true);
        Wait(() => cpt.Ready.Others.Any(o => o is ("FO", true)));
        Assert.False(cpt.Ready.AllReady);
        nav.Ready.Answer(true);
        Wait(() => _all.All(o => o.Ready.AllReady));
    }

    [Fact]
    public void AnObserverMayNothing()
    {
        One cpt = Join("cpt"), obs = Join("obs", CrewPost.Observer);
        foreach (var (area, _, _) in CrewAreas.Listed)
        {
            Assert.False(obs.Crew.May(area), area.ToString());
            Assert.False(cpt.Crew.May("obs", area), area.ToString());
            cpt.Crew.SetAccess("obs", area, true);      // not even then
            Assert.False(cpt.Crew.Has("obs", area));
        }
        obs.Crew.Join();       // not the one who made the session: that one may always choose the areas
        Assert.False(obs.Crew.MayEdit);
        Assert.False(obs.List.Choose("X", Text));
        cpt.List.Choose("Test", Text); Wait(() => obs.List.Sections.Count == 2);
        obs.List.Tick(0, true);
        Assert.Null(obs.List.TickedBy(0));
        // A tick all the same, from an app that doesn't ask.
        obs.Net.SendAll(new ListTicks(1, "cpt", [new(0, 5, "obs", "obs")]));
        Thread.Sleep(150);
        Assert.Null(cpt.List.TickedBy(0));
        // Alone, it is their own aircraft.
        obs.Net.Disconnect();
        Wait(() => obs.Crew.May(CrewArea.Fuel));
    }

    [Fact]
    public void OnTheseTheEngineerCanHaveTheThrottles()
    {
        foreach (var (name, levers) in new[] { ("microsoft_aircraft_b707", 8), ("SD_Yak40_MSFS", 3) })
        {
            Assert.True(Definitions.TryLoadTree(name + ".yaml", out var tree));
            Assert.Equal(levers, tree.Master.Count(d => d.Engine));
            Assert.DoesNotContain(tree.Shared, d => d.Get.Contains("THROTTLE_1") && !d.Get.Contains("FRICTION") || d.Get.Contains("THROTTLE LEVER"));
        }
    }
}

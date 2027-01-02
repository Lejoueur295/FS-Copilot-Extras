namespace FsCopilot.Tests;

using System.Collections.Generic;
using System.IO;
using System.Linq;
using FsCopilot.Simulation;
using Xunit;

// One file per aircraft in Extras\, for FsCopilotExtras.
public class ExtrasTests
{
    private static ExtraAircraft Read(string yaml) => ExtraAircraft.Parse(yaml, "test.yaml");

    [Fact]
    public void ThreeLinesAreEnough()
    {
        var a = Read("name: New Jet\naircraft: my-new-jet\ncontrols: yes\n");
        Assert.Empty(a.Problems);
        Assert.All(a.Sticks!.Shared, Assert.True);
        Assert.Equal("AXIS_ELEVATOR_SET", a.Sticks.Events[0]);
        Assert.False(a.Sticks.HasPriority || a.Sticks.Callouts || a.Weights || a.Position);
        Assert.Null(a.Typing);
        Assert.Same(a, ExtraAircraft.Pick([a], "vendor-my-new-jet-v2"));
        Assert.Null(ExtraAircraft.Pick([a], "another-jet"));
    }

    [Fact]
    public void TheTwoFilesSayWhatWasInTheCode()
    {
        var a350 = ExtraAircraft.For("inibuilds-aircraft-a350")!;
        var a380 = ExtraAircraft.For("inibuilds-a380")!;
        Assert.Equal(("A350", "A380"), (a350.Name, a380.Name));
        foreach (var a in new[] { a350, a380 })
        {
            Assert.Empty(a.Problems);
            Assert.True(a is { Weights: true, Position: true, Sticks.Callouts: true });
            Assert.Equal("L:INI_PREFERRED_SEAT", a.Sticks!.Seat);
            Assert.Equal(["L:INI_CPT_PRIORITY_UPPER_LIGHT", "L:INI_CPT_PRIORITY_LOWER_LIGHT", "L:INI_FO_PRIORITY_UPPER_LIGHT", "L:INI_FO_PRIORITY_LOWER_LIGHT"], a.Sticks.Lights);
            Assert.Equal("L:INI_FMC2_KEY_INPUT", a.Typing!.FieldVariable(2));
        }
        Assert.Equal("L:INI_IS_LOADING", a350.Boarding);
        Assert.Null(a380.Boarding);
        Assert.Equal((RedSignal.Change, RedSignal.Press), (a350.Sticks!.Red, a380.Sticks!.Red));
        Assert.Equal(("L:INI_MCDU2_DECIMAL", "L:INI_MCDU2_DOT"), (a350.Typing!.Variable(2, "DECIMAL"), a380.Typing!.Variable(2, "DECIMAL")));
        Assert.True(a350.Typing.WithClicks);
        Assert.False(a380.Typing.WithClicks);
    }

    [Theory]
    [InlineData("name: X\naircraft: xjet\ncontrls: yes", "line 3: 'contrls' is not known. Is it 'controls'?")]
    [InlineData("aircraft: xjet\ncontrols:\n  share: [pitch, yaw]", "line 3: 'yaw' is not one of")]
    [InlineData("aircraft: xjet\ncontrols:\n  priority_button:\n    captain: RED", "line 4: 'RED' is not a variable")]
    [InlineData("aircraft: xjet\ncontrols:\n  priority_button:\n    both: L:RED\n    signal: held", "needs 'captain:' and 'first_officer:'")]
    [InlineData("aircraft: xjet\ntyping:\n  key: L:MCDU_{key}\n  field: L:F{side}", "line 3: needs {side} and {key}")]
    [InlineData("aircraft: xjet\ntyping:\n  key: H:CDU_{side}\n  field: L:F", "line 3: needs {key}")]
    [InlineData("aircraft: xjet\ntyping:\n  key: CDU_{key}\n  field: L:F", "is not a key: it starts with")]
    [InlineData("aircraft: xjet\nswitches:\n  - name: X", "each switch needs")]
    [InlineData("aircraft: xjet\nlevers: [THRUST]", "is not a variable as it stands")]
    [InlineData("aircraft: xjet\ntyping:\n  key: L:MCDU{side}_{key}", "needs both 'key:' and 'field:'")]
    [InlineData("aircraft: xjet\nposition: yes", "'position:' needs 'controls:'")]
    [InlineData("aircraft: xjet\nweights: maybe", "line 2: 'weights:' is yes or no")]
    [InlineData("aircraft: A", "is too short")]
    [InlineData("name: X", "'aircraft:' is missing")]
    [InlineData("aircraft: xjet\n controls: yes\n  x", "can't be read")]
    [InlineData("# nothing", "nothing in it yet")]
    public void AMistakeIsSaidWithItsLine(string yaml, string says) => Assert.Contains(Read(yaml).Problems, p => p.Contains(says));

    [Fact]
    public void AMistakeLeavesTheRestWorking()
    {
        var a = Read("aircraft: xjet\nweights: yes\ncontrols:\n  callouts: yes\n  seet: L:X\n  priority_lights:\n    captain_red: L:RED\n");
        Assert.Single(a.Problems);
        Assert.True(a.Weights && a.Sticks!.Callouts);
        Assert.Equal("L:RED", a.Sticks!.Lights[0]);
    }

    [Fact]
    public void TheLongestNameWinsAndTheFenixHasNone()
    {
        var any = Read("name: any\naircraft: a380");
        var ini = Read("name: ini\naircraft: inibuilds-a380");
        Assert.Same(ini, ExtraAircraft.Pick([any, ini], "inibuilds-a380"));
        Assert.Same(any, ExtraAircraft.Pick([any, ini], "FlyByWire_A380_842"));
        Assert.Null(ExtraAircraft.Pick([Read("aircraft: FNX_32X")], "FNX_32X"));
        Assert.Null(ExtraAircraft.Pick([any], ""));
    }

    [Fact]
    public void AStartingFileDoesNothingYetAndItsLinesAreRight()
    {
        var text = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Extras", "New aircraft.txt"));
        var a = Read(text);
        Assert.Empty(a.Problems);
        Assert.True(a.Sticks is null && a.Typing is null && !a.Weights && !a.Position);
        Assert.Equal(["part-of-the-folder-name"], a.Folders);
        // Every example line taken into use (all but the short "controls: yes") is one the reader knows.
        var all = string.Join("\n", text.Split('\n').Select(l => l.TrimEnd('\r'))
            .Where(l => l != "# controls: yes")
            .Select(l => System.Text.RegularExpressions.Regex.IsMatch(l, @"^# ( *)(- )?[a-zA-Z_]+:( |$)") && !l.Contains("README") ? l[2..] : l));
        var full = Read(all);
        Assert.Empty(full.Problems);
        Assert.True(full is { Weights: true, Position: true, Typing: not null } && full.Sticks!.Drawn.All(x => x is not null));
        Assert.True(full.Sticks!.Linked && full.Switches.Count == 1 && full.Levers.Count == 2);
    }

    [Fact]
    public void AnAircraftWithoutAFileGetsNothing()
    {
        var one = Read("aircraft: my-boeing\ncontrols: yes");
        Assert.Null(ExtraAircraft.Pick([one], "PMDG 737-800"));
        Assert.Null(ExtraAircraft.Pick([], "my-boeing"));
        Assert.NotNull(ExtraAircraft.Pick([one], "my-boeing-700"));
    }

    [Fact]
    public void LinkedYokesDoNotDoubleButStillFightEachOther()
    {
        var boeing = Read("aircraft: my-boeing\ncontrols:\n  linked: yes").Sticks!;
        var airbus = Read("aircraft: my-airbus\ncontrols: yes").Sticks!;
        Assert.Equal(8000, boeing.Together(0, 8000, 6000));
        Assert.Equal(-8000, boeing.Together(1, -6000, -8000));
        Assert.Equal(2000, boeing.Together(0, 8000, -6000));
        Assert.Equal(6000, boeing.Together(0, 0, 6000));
        Assert.Equal(14000, airbus.Together(0, 8000, 6000));
        Assert.Equal(9000, airbus.Together(4, 9000, 3000));
        var bombardier = Read("aircraft: my-bombardier\ncontrols:\n  linked: [rudder, tiller]");
        Assert.Empty(bombardier.Problems);
        Assert.Equal((14000, 8000), (bombardier.Sticks!.Together(0, 8000, 6000), bombardier.Sticks!.Together(2, 8000, 6000)));
        Assert.Contains("'brakes'", Assert.Single(Read("aircraft: my-bombardier\ncontrols:\n  linked: [rudder, brakes]").Problems));
    }

    [Fact]
    public void CalloutsCanBeTheAircraftsOwn()
    {
        var own = Read("aircraft: xjet\ncontrols:\n  callouts:\n    priority_left: L:X Aural Left");
        Assert.Empty(own.Problems);
        Assert.True(own.Sticks!.Callouts);
        Assert.Equal([null, "L:X Aural Left", null], own.Sticks.Calls);
        Assert.True(Read("aircraft: xjet\ncontrols:\n  callouts: yes").Sticks!.Callouts);
        Assert.False(Read("aircraft: xjet\ncontrols:\n  callouts: no").Sticks!.Callouts);
        Assert.False(Read("aircraft: xjet\ncontrols: yes").Sticks!.Callouts);
    }

    [Fact]
    public void ScreensKeepTheSamePage()
    {
        var a = Read("""
            aircraft: xjet
            screens:
              mouse: [MainDisplay, Tablet]
              pages:
                - screen: MainDisplay
                  each: {d: [1, 2], h: [1, 2]}
                  value: shown.{d}.{h}.page
                  set: shown/setPage
                  with: "{index: {d}, half: {h}, page: value}"
                - screen: MainDisplay
                  value: map.range
                  up: map/more
                  down: map/less
                  with: "5"
            """);
        Assert.Empty(a.Problems);
        Assert.Equal(["MainDisplay", "Tablet"], a.Screens!.Mouse);
        Assert.Equal(5, a.Screens.Pages.Count);
        Assert.Equal(("L:FSC_PAGE_SHOWN_2_1_PAGE", "shown.2.1.page", """{"index":2,"half":1,"page":"value"}"""), (a.Screens.Pages[2].Variable, a.Screens.Pages[2].Read, a.Screens.Pages[2].With));
        Assert.Equal("5", a.Screens.Pages[4].With);
        Assert.True(a.Screens.Has("MainDisplay|side=left"));
        Assert.False(a.Screens.Has("Tablet"));
        var line = new Definition(true, a.Screens.Pages[2].Variable, a.Screens.Pages[2].Command, null);
        Assert.Equal("4 (>L:FSC_PAGE_SHOWN_2_1_PAGE_TO) (L:FSC_PAGE_COUNT) 1 + (>L:FSC_PAGE_COUNT)", line.Set(3.0, 0.0));
        Assert.Equal("1 (>L:FSC_PAGE_SHOWN_2_1_PAGE_TO) (L:FSC_PAGE_COUNT) 1 + (>L:FSC_PAGE_COUNT)", line.Set(0.0, 2.0));
        Assert.Equal("", line.Set(-1.0, 2.0));
    }

    [Fact]
    public void TheSessionHasTheSimBriefIdAndTheSettings()
    {
        var a = Read("""
            aircraft: xjet
            session:
              simbrief:
                screens: [TabletL, TabletR]
                field: ofp_id
              settings:
                - L:JET_KG
                - variable: L:JET_CPDLC
                  except: [1, 2.5]
            """);
        Assert.Empty(a.Problems);
        Assert.Equal([new ExtraField("TabletL", "ofp_id"), new ExtraField("TabletR", "ofp_id")], a.Screens!.Fields);
        Assert.True(a.Screens.Shares("ofp_id"));
        Assert.Equal(["ofp_id"], a.Simbrief);
        Assert.Empty(Read("aircraft: xjet\nscreens:\n  session_fields:\n    - screens: A\n      field: x").Simbrief);
        Assert.Equal(["L:JET_KG", "L:JET_CPDLC"], a.Settings.Select(s => s.Variable));
        Assert.Null(a.Settings[0].Command);
        var line = new Definition(false, "L:JET_CPDLC, Number", a.Settings[1].Command, null) { Session = true };
        Assert.Equal(("L:JET_CPDLC", "", "", "2 (>L:JET_CPDLC)"), (line.Get, line.Set(1.0, 0.0), line.Set(2.5, 0.0), line.Set(2.0, 0.0)));
        // Settings are the pilot in control's: those lines are written through ParseSet, which must leave the
        // value alone too.
        object[] Written(Definition d, double v) { d.ParseSet(v, 0.0, out _, out var values); return values; }
        Assert.Equal((0, 0, 1), (Written(line, 1).Length, Written(line, 2.5).Length, Written(line, 2).Length));
        Assert.Single(Written(new Definition(false, "L:JET_KG", null, null), 0));
        Assert.Single(Written(new Definition(false, "A:TYPO", "`${value} (>K:TYPO)", null), 1));   // unreadable: as it always was
        // Next to screens: of its own, and a list of boxes.
        var both = Read("aircraft: xjet\nscreens:\n  mouse: [A]\nsession:\n  simbrief:\n    - screens: A\n      field: x\n    - screens: B\n      field: y");
        Assert.Empty(both.Problems);
        Assert.Equal((1, 2, 0), (both.Screens!.Mouse.Count, both.Screens.Fields.Count, both.Settings.Count));
        Assert.Null(Read("aircraft: xjet\nsession:\n  settings: [L:JET_KG]").Screens);
    }

    [Fact]
    public void ATabletCanKeepItsOptionsInItsOwnScript()
    {
        var a = Read("""
            aircraft: xjet
            session:
              simbrief: {screens: [Tab|ca, Tab|fo], field: Settings.simbrief_id, takes: name}
              page_values:
                - screens: [Tab|ca]
                  values: [Settings.weight_unit, Settings.unit_set.weight]
                  event: prefs_saved
            """);
        Assert.Empty(a.Problems);
        Assert.True(a.SimbriefNames);
        Assert.Equal(["Settings.simbrief_id"], a.Simbrief);
        Assert.Equal([new ExtraField("Tab|ca", "Settings.simbrief_id"), new ExtraField("Tab|fo", "Settings.simbrief_id"),
            new ExtraField("Tab|ca", "Settings.weight_unit", "prefs_saved"), new ExtraField("Tab|ca", "Settings.unit_set.weight", "prefs_saved")], a.Screens!.Fields);
        Assert.True(a.Screens.Shares("Settings.weight_unit"));
        Assert.False(Read("aircraft: xjet\nsession:\n  simbrief:\n    screens: A\n    field: x").SimbriefNames);
        Assert.Equal(["label:SimBrief User ID"], Read("aircraft: xjet\nsession:\n  simbrief:\n    screens: [A, B]\n    label: SimBrief User ID").Simbrief);
        Assert.Contains("not a place in the page's script", Assert.Single(Read("aircraft: xjet\nsession:\n  page_values:\n    - screens: A\n      values: \"alert(1)\"").Problems));
        Assert.Contains("needs 'screens:' and 'values:'", Assert.Single(Read("aircraft: xjet\nsession:\n  page_values:\n    - screens: A").Problems));
    }

    [Fact]
    public void ASwitchThatOnlyChangesOverIsNotPressedWhenItIsThere()
    {
        bool Always(string get, string set) => new Definition(true, get, set, null).AlwaysThePress;
        Assert.True(Always("L:switch_202_a, Number", "20201 (>K:ROTOR_BRAKE)"));
        Assert.True(Always("A:X, Bool", "1 (>B:X_Toggle)"));
        Assert.False(Always("L:A, Number", "`${value} (>K:A_SET)`"));
        Assert.False(Always("L:A, Number", "(>K:A_SET)"));          // gets the value
        Assert.False(Always("H:KEY", "1 (>K:KEY)"));               // an event: every one counts
        Assert.False(Always("L:A, Number", "1 (>L:A_TO)"));
    }

    [Fact]
    public void The777LinesSayWhatThePmdgUnderstands()
    {
        const string no = "0 (>K:ROTOR_BRAKE)";
        string At(string get, string set, double value, double here) => new Definition(true, get, set, null).Set(value, here).Trim();
        var spd = "value <= 0 ? '0 (>K:ROTOR_BRAKE)' : value < 10 ? `${Math.round(value * 1000)} (>K:#84135)` : `${value} (>K:#84134)`";
        Assert.Equal(("250 (>K:#84134)", "840 (>K:#84135)", no), (At("L:S", spd, 250, 240), At("L:S", spd, 0.84, 0.8), At("L:S", spd, 0, 240)));
        var vs = "value < -9999 ? '0 (>K:ROTOR_BRAKE)' : value !== 0 && Math.abs(value) < 10 ? `${Math.round(value * 10 + 100)} (>K:#84139)` : `${value + 10000} (>K:#84138)`";
        Assert.Equal(("8200 (>K:#84138)", "82 (>K:#84139)", "10000 (>K:#84138)", no), (At("L:V", vs, -1800, 0), At("L:V", vs, -1.8, 0), At("L:V", vs, 0, 500), At("L:V", vs, -20000, 0)));
        var door = "`${value === 100 && current === 0 || value === 0 && current === 100 ? 1401101 : 0} (>K:ROTOR_BRAKE)`";
        Assert.Equal(("1401101 (>K:ROTOR_BRAKE)", "1401101 (>K:ROTOR_BRAKE)", no, no), (At("L:D", door, 100, 0), At("L:D", door, 0, 100), At("L:D", door, 100, 63), At("L:D", door, 44, 0)));
        Assert.True(Coordinator.Checkable(new Definition(true, "L:S", spd, null)) && Coordinator.Checkable(new Definition(true, "L:V", vs, null)) && Coordinator.Checkable(new Definition(true, "L:D", door, null)));
    }

    [Theory]
    [InlineData("settings: [L:A_ONE, L:A_ONE]", "there twice")]
    [InlineData("settings: [\"L:A_ONE, Number\"]", "is not a variable")]
    [InlineData("settings: [A:SIM ON GROUND]", "is not a variable")]
    [InlineData("settings:\n    - except: 1", "each setting is a variable")]
    [InlineData("settings:\n    - variable: L:A_ONE\n      except: no", "is not a number")]
    [InlineData("simbrief:\n    field: x", "needs 'screens:' and either 'field:' or 'label:'")]
    [InlineData("simbrief:\n    screens: A\n    field: x\n    label: y", "needs 'screens:' and either 'field:' or 'label:'")]
    [InlineData("setings: [L:A_ONE]", "Is it 'settings'?")]
    public void AMistakeInTheSessionIsSaid(string lines, string said) =>
        Assert.Contains(said, Assert.Single(Read("aircraft: xjet\nsession:\n  " + lines).Problems));

    [Fact]
    public void TheAircraftSettingsAreInOnePlaceOnly()
    {
        var from = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(from, "FsCopilot.sln"))) from = Path.GetDirectoryName(from)!;
        foreach (var (extras, profile, count) in new[] { ("A350", "A350", 89), ("inibuilds-a380", "inibuilds-a380", 76), ("synaptic-a220", "synaptic_a220", 13) })
        {
            var a = ExtraAircraft.Parse(File.ReadAllText(Path.Combine(from, "Extras", extras + ".yaml")), extras);
            Assert.Empty(a.Problems);
            Assert.Equal(count, a.Settings.Count);
            var lines = File.ReadAllLines(Path.Combine(from, "Definitions", profile + ".yaml"));
            foreach (var s in a.Settings) Assert.DoesNotContain(lines, l => l.Contains("- get: " + s.Variable + ","));
        }
    }

    [Fact]
    public void ScreensThatAreCompared()
    {
        var a = Read("""
            aircraft: xjet
            screens:
              tabs:
                - screen: Touch
                  buttons: ".menu .button"
                  lit: .active
              avionics:
                screen: Upper
                settings: [mapRange_3, trafficEnabled_3]
                own_settings: [windFormat]
                flight_plans: [0]
                edited_plan: {plan: 1, while: L:JET_EXEC}
                values:
                  - event: speed_set
                    by: [type, label]
                    value: speed
                    ignore: [econ]
            """);
        Assert.Empty(a.Problems);
        Assert.Equal([new ExtraTabs("Touch", ".menu .button", "active")], a.Screens!.Tabs);
        var x = a.Screens.Avionics!;
        Assert.Equal(["mapRange_3", "trafficEnabled_3", "windFormat"], x.Settings);
        Assert.Equal(["windFormat"], x.Own);
        Assert.Equal([0], x.Plans);
        Assert.Equal((1, "L:JET_EXEC", ""), (x.EditedPlan, x.EditedWhile, x.PlansName));
        Assert.Equal(("speed_set", "speed"), (x.Values[0].Event, x.Values[0].Value));
        Assert.Equal(["econ"], x.Values[0].Ignore);
        Assert.True(a.Screens.Compares("Touch") && a.Screens.Compares("Upper|Index=3"));
        Assert.False(a.Screens.Compares("Lower"));
        Assert.False(Read("aircraft: xjet\nscreens:\n  mouse: [A]").Screens!.Compares("A"));
    }

    [Fact]
    public void WhatDrivesTheLevers()
    {
        Assert.Equal(("L:JET_AT", (double?)3), Read("aircraft: xjet\nlevers: [L:TLA]\nlevers_driven: L:JET_AT = 3").LeversDriven);
        Assert.Equal(("A:AUTOPILOT THROTTLE ARM", (double?)null), Read("aircraft: xjet\nlevers: [L:TLA]\nlevers_driven: \"A:AUTOPILOT THROTTLE ARM\"").LeversDriven);
        Assert.Contains("is not a variable", Assert.Single(Read("aircraft: xjet\nlevers_driven: on").Problems));
    }

    [Fact]
    public void AnFmcThatKeepsItsPagesInARouter()
    {
        var a = Read("aircraft: xjet\nscreens:\n  tabs:\n    - {screen: fmc, router: fsInstrument.router}");
        Assert.Empty(a.Problems);
        Assert.Equal(new ExtraTabs("fmc", "", "", "fsInstrument.router"), Assert.Single(a.Screens!.Tabs));
        Assert.True(a.Screens.Compares("fmc|Index=2"));
    }

    [Theory]
    [InlineData("tabs:\n    - screen: A", "needs 'screen:', 'buttons:' and 'lit:'")]
    [InlineData("avionics:\n    settings: [a]", "needs 'screen:'")]
    [InlineData("avionics:\n    screen: A", "needs 'settings:'")]
    [InlineData("avionics:\n    screen: A\n    settings: [a]\n    own_settings: [a]", "one of them is enough")]
    [InlineData("avionics:\n    screen: A\n    flight_plans: [x]\n    settings: [a]", "not the number of a flight plan")]
    [InlineData("avionics:\n    screen: A\n    settings: [a]\n    edited_plan: {plan: 1}", "needs 'while:'")]
    public void MistakesInComparedScreens(string text, string says) =>
        Assert.Contains(says, Assert.Single(Read("aircraft: xjet\nscreens:\n  " + text).Problems));

    [Fact]
    public void WhatADisplayShowsTravels()
    {
        var json = "{\"d\":{\"s:mapRange_3\":\"20\"}}";
        Assert.Equal((json, "1234.5.1.2"), DisplayCompare.Unpack(DisplayCompare.Pack(json, "1234.5.1.2")));
        foreach (var bad in new[] { "", "x", "5|", "5|???", "5|AAAA", DisplayCompare.Pack(json, "") }) Assert.Null(DisplayCompare.Unpack(bad));
        Assert.Null(DisplayCompare.Unpack(DisplayCompare.Pack("not json", "1")));
        Assert.Null(DisplayCompare.Unpack(DisplayCompare.Pack("\"" + new string('a', 5_000_000) + "\"", "1")));
    }

    [Fact]
    public void WhoTouchedTheDisplaysLastCounts()
    {
        long now = 100_000;
        LastActs one = new(() => now), two = new(() => now);
        // One is in control. Each PC hears the other a while after it was sent, both must come to the same answer.
        bool Agree(bool oneWins, int lag = 900)
        {
            for (var i = 0; i < 2; i++)
            {
                var fromTwo = two.Stamp(false); now += lag; one.Mine(fromTwo, true);
                var fromOne = one.Stamp(true); now += lag; two.Mine(fromOne, false);
            }
            return one.Mine(two.Stamp(false), true) == oneWins && two.Mine(one.Stamp(true), false) == !oneWins;
        }
        Assert.True(Agree(true));                 // nobody yet: the pilot in control
        two.Own(); now += 5000; Assert.True(Agree(false));
        one.Own(); now += 5000; Assert.True(Agree(true));
        now += 5000; one.Own(); two.Own(); Assert.True(Agree(true, 100));   // together: the pilot in control
        now += 5000; one.Own(); now += 600; two.Own(); Assert.True(Agree(false));   // closer together than the way takes
        now += 5000; two.Own(); now += 600; one.Own(); Assert.True(Agree(true));
        var old = one.Stamp(true); two.Own(); Assert.True(two.Mine(old, false));    // that one doesn't know the newest touch
        Assert.True(Agree(false));
        Assert.True(two.Mine("nonsense", false));
        one.Start(true); two.Start(false); Assert.True(Agree(true));   // before the session doesn't count
    }

    [Fact]
    public void ScreensWithOwnPartsSessionFieldsAndTheKeyboard()
    {
        var a = Read("""
            aircraft: xjet
            screens:
              private: [settings]
              session_fields:
                - screens: [TabletL, TabletR]
                  field: simbrief
              keyboard:
                screen: Keys|side=left
                text: Jet.Line
                enter: H:JET_ENTER
            """);
        Assert.Empty(a.Problems);
        Assert.Equal(["settings"], a.Screens!.Private);
        Assert.Equal([new ExtraField("TabletL", "simbrief"), new ExtraField("TabletR", "simbrief")], a.Screens.Fields);
        Assert.Equal(("Keys|side=left", "Jet.Line"), (a.Screens.Typed!.Screen, a.Screens.Typed.Text));
        Assert.Equal(["H:JET_ENTER"], a.Screens.Typed.Enter);
        Assert.Empty(a.Screens.Typed.Fields);
        Assert.True(a.Screens.Shares("simbrief") && a.Screens.Shares("keyboard"));
        Assert.False(a.Screens.Shares("password"));
        Assert.False(Read("aircraft: xjet\nscreens:\n  mouse: [A]").Screens!.Shares("keyboard"));
        Assert.Single(Read("aircraft: xjet\nscreens:\n  keyboard:\n    screen: A\n    text: B\n    enter: L:C").Problems);
        // A line for each pilot: not shared while it's typed, it goes with the click.
        var own = Read("aircraft: xjet\nscreens:\n  keyboard:\n    text: B\n    enter: [H:C, B Enter]\n    fields: [DU]");
        Assert.Empty(own.Problems);
        Assert.Equal(["H:C", "B Enter"], own.Screens!.Typed!.Enter);
        Assert.Equal(["DU"], own.Screens.Typed.Fields);
        Assert.False(own.Screens.Shares("keyboard"));
        Assert.Single(Read("aircraft: xjet\nscreens:\n  keyboard:\n    screen: A\n    text: B\n    enter: H:C\n    fields: [DU]").Problems);
        Assert.Single(Read("aircraft: xjet\nscreens:\n  session_fields:\n    - field: x").Problems);
    }

    [Theory]
    [InlineData("value: a.b", "needs 'set:'")]
    [InlineData("value: a.b\n      up: x/more", "needs 'set:'")]
    [InlineData("set: x/set", "needs 'screen:' and 'value:'")]
    [InlineData("value: a.b\n      set: x/set\n      with: '{a: {'", "'with:' can't be read")]
    public void ScreenMistakesAreSaid(string lines, string says) =>
        Assert.Contains(says, Assert.Single(Read($"aircraft: xjet\nscreens:\n  pages:\n    - screen: Main\n      {lines}").Problems));

    [Fact]
    public void TheFilesThatComeWithTheAppHaveNoMistakes()
    {
        var from = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(from, "FsCopilot.sln"))) from = Path.GetDirectoryName(from)!;
        var files = Directory.GetFiles(Path.Combine(from, "Extras"), "*.yaml");
        Assert.True(files.Length >= 3);
        foreach (var f in files) Assert.Empty(Read(File.ReadAllText(f)).Problems);
    }

    [Theory]
    [InlineData("L:A22X R Sidestick X", true)]     // some aircraft have spaces in their names
    [InlineData("L:INI_STICK", true)]
    [InlineData("A:RUDDER POSITION", false)]       // can't be written
    [InlineData("'L:STICK, Number'", false)]
    [InlineData("'L:STICK) 1 (>L:OTHER'", false)]
    public void NamesThatAreWritten(string name, bool fine) =>
        Assert.Equal(fine, Read($"aircraft: xjet\ncontrols:\n  drawn_sticks:\n    captain_roll: {name}").Problems.Count() == 0);

    [Theory]
    [InlineData("L:CDU_{side}_{key}", "[L, R]", null, "L:CDU_R_A")]
    [InlineData("H:FMC_{side}_BTN_{key}", "[1, 2]", "(>H:FMC_2_BTN_A)", null)]
    [InlineData("K:#{key}", "[1, 2]", "1 (>K:#A)", null)]
    [InlineData("'{key} (>L:CDU_{side}_KEY)'", "[left, right]", "A (>L:CDU_right_KEY)", null)]
    public void KeysOfAnyKind(string key, string sides, string? command, string? variable)
    {
        var a = Read($"aircraft: xjet\ntyping:\n  key: {key}\n  field: L:F\n  sides: {sides}");
        Assert.Empty(a.Problems);
        Assert.Equal(command, a.Typing!.Command(2, "A"));
        if (variable != null) Assert.Equal(variable, a.Typing.Variable(2, "A"));
        Assert.False(a.Typing.FieldHasSide);
    }

    [Fact]
    public void OwnSwitchesAndLevers()
    {
        var a = Read("name: Jet\naircraft: xjet\nlevers: [L:TLA_*]\nswitches:\n  - name: Radios\n    variables: [L:RADIO_*, 'B:XY']\n  - name: Trays\n    on: yes\n    variables: L:TRAY");
        Assert.Empty(a.Problems);
        Assert.True(a.IsLever("L:TLA_1") && !a.IsLever("L:TL"));
        Assert.True(a.Switches[0].Has("L:radio_2") && !a.Switches[0].Has("L:TRAY") && !a.Switches[0].On && a.Switches[1].On);
        var settings = new Settings();
        Assert.False(settings.IsOn(a, a.Switches[0]));
        Assert.True(settings.IsOn(a, a.Switches[1]));
        settings.Switches = new() { ["Jet|Radios"] = true };
        Assert.True(settings.IsOn(a, a.Switches[0]));
    }

    [Fact]
    public void AProfilesOwnAxisLinesAreTheControls()
    {
        var all = Read("aircraft: my-boeing\ncontrols: yes").Sticks!;
        var noTiller = Read("aircraft: my-boeing\ncontrols:\n  share: [pitch, roll]").Sticks!;
        var tiller = new Definition(false, "A:STEER INPUT CONTROL, Position 16k", "`${value * -1} (>K:AXIS_STEERING_SET)`", null);
        Assert.True(Coordinator.MovesControls(tiller, all));
        Assert.False(Coordinator.MovesControls(tiller, noTiller));
        Assert.False(Coordinator.MovesControls(new Definition(false, "A:RUDDER TRIM PCT", "(>K:RUDDER_TRIM_SET_EX1)", null), all));
    }

    [Fact]
    public void ASavedChangeCountsAndABrokenOneKeepsTheOldFile()
    {
        var folder = Directory.CreateTempSubdirectory("extras").FullName;
        try
        {
            var files = new ExtraFiles(folder);
            Assert.False(files.Refresh());
            string jet = Path.Combine(folder, "jet.yaml"), other = Path.Combine(folder, "other.yaml");
            var clock = DateTime.UtcNow;
            void Save(string file, string text) { File.WriteAllText(file, text); File.SetLastWriteTimeUtc(file, clock = clock.AddSeconds(2)); }
            Save(jet, "aircraft: xjet\ncontrols: yes");
            Save(other, "aircraft: other");
            Assert.True(files.Refresh());
            Assert.False(files.Refresh());
            var kept = files.All.Single(a => a.Folders[0] == "other");
            Save(jet, "aircraft: xjet\ncontrols: yes\nweights: yes");
            Assert.True(files.Refresh());
            var good = files.All.Single(a => a.Folders[0] == "xjet");
            Assert.True(good.Weights);
            Assert.Same(kept, files.All.Single(a => a.Folders[0] == "other"));   // not touched: nothing restarts for it
            var said = new List<string>();
            Save(jet, "aircraft: xjet\n controls: yes\n  wei");
            Assert.False(files.Refresh(said.Add));
            Assert.Same(good, files.All.Single(a => a.Folders[0] == "xjet"));
            Assert.Contains(said, s => s.Contains("what it said before stays"));
            File.Delete(jet);
            Assert.True(files.Refresh());
            Assert.Single(files.All);
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public void ATabletCanKeepItsOptionsInTheSimulatorsStorage()
    {
        var a = Read("""
            aircraft: xjet
            screens: {private: [/settings], tabs: {screen: TAB, router: react, while: nav}}
            session:
              simbrief: {screens: TAB, stored: SB_ID, prefix: X_, event: SAID}
              page_values:
                screens: TAB
                prefix: X_
                event: SAID
                stored: {UNIT: "true", ALIGN: REAL}
            """);
        Assert.Empty(a.Problems);
        Assert.True(a.Screens!.Compares("TAB"));
        Assert.Equal([new ExtraTabs("TAB", "", "nav", "react")], a.Screens.Tabs);
        Assert.Equal(["stored:X_SB_ID"], a.Simbrief);
        Assert.Equal([new ExtraField("TAB", "stored:X_SB_ID", "SAID", null, "X_"), new ExtraField("TAB", "stored:X_UNIT", "SAID", "true", "X_"),
            new ExtraField("TAB", "stored:X_ALIGN", "SAID", "REAL", "X_")], a.Screens.Fields);
        Assert.Single(Read("aircraft: xjet\nsession:\n  page_values:\n    screens: A\n    stored: {\"a b\": 1}").Problems);
        Assert.Single(Read("aircraft: xjet\nsession:\n  page_values:\n    screens: A\n    stored: {A: }").Problems);
        Assert.Single(Read("aircraft: xjet\nsession:\n  simbrief: {screens: A, stored: \"a;b\"}").Problems);
    }
}

using FsCopilot.Simulation;

// The A350's speed knob: in managed speed the aircraft moves the number by itself, only a selected one is shared.
public class A350Tests
{
    private static readonly Definitions Profile = Definitions.Load(A220Tests.CopyProfile("A350", "modules/fuel.yaml"));
    private static Definition Line(string get) => Profile.Single(d => d.Get == get);

    [Fact]
    public void ThePulledKnobIsPulledOnTheOtherPcToo()
    {
        var mode = Line("L:INI_managed_speed");
        Assert.Equal("1 (>L:INI_FCU_SELECTED_SPEED_BUTTON)", mode.Set(0.0, 1.0));
        Assert.Equal("1 (>L:INI_FCU_MANAGED_SPEED_BUTTON)", mode.Set(1.0, 0.0));
        Assert.True(Coordinator.Checkable(mode));
        Assert.DoesNotContain(Profile, d => d.Get is "L:INI_FCU_SELECTED_SPEED_BUTTON" or "L:INI_FCU_MANAGED_SPEED_BUTTON");
    }

    [Theory]
    [InlineData(280, 251, "251")]
    [InlineData(0.83525, 0.8, "0.8")]
    public void ASelectedSpeedIsWrittenOnceTheKnobIsPulled(double here, double there, string text)
    {
        var dial = Line("L:INI_AIRSPEED_DIAL");
        Assert.True(dial.Chased);
        Assert.Equal("L:INI_managed_speed = 0", dial.When);
        Assert.Equal($"{text} (>L:INI_AIRSPEED_DIAL)", dial.Set(there, here));

        var knob = new KnobChase(dial.Steps, false, dial.Wait);
        Assert.False(knob.Moved(here, settled: false));        // managed: the aircraft's own number stays here
        knob.Want(there, here, 1000);
        Assert.Equal(KnobChase.Do.Nothing, knob.Next(false, 2000));   // not pulled yet
        Assert.Equal(KnobChase.Do.Click, knob.Next(true, 2025));
        Assert.False(knob.Moved(there));                       // written by us, not sent back
        Assert.Equal(KnobChase.Do.Reached, knob.Next(true, 2300));
        Assert.True(knob.Moved(there + dial.Steps * 2));       // the pilot's own hand
    }
}

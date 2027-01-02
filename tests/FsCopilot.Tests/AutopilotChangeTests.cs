namespace FsCopilot.Tests;

using FsCopilot.Simulation;

public class AutopilotChangeTests
{
    private static readonly DateTime At = new(2027, 1, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Never = DateTime.MinValue;

    [Fact]
    public void Switched_on_is_the_pilot() => Assert.True(AutopilotChange.ByPilot(true, 0.0, At, Never, Never));

    [Fact]
    public void The_red_button_is_the_pilot() => Assert.True(AutopilotChange.ByPilot(false, 1.0, At, Never, Never));

    [Fact]
    public void Its_own_button_is_the_pilot() => Assert.True(AutopilotChange.ByPilot(false, 2.0, At, At.AddMilliseconds(-100), Never));

    [Fact]
    public void Dropped_by_itself_is_not()
    {
        Assert.False(AutopilotChange.ByPilot(false, 2.0, At, Never, Never));
        Assert.False(AutopilotChange.ByPilot(false, 2.0, At, At.AddMinutes(-2), Never));
        Assert.False(AutopilotChange.ByPilot(false, null, At, Never, Never));
    }

    [Fact]
    public void Pushing_the_stick_is_the_pilot()
    {
        Assert.True(AutopilotChange.ByPilot(false, 2.0, At, Never, Never, pushed: true));
        Assert.False(AutopilotChange.ByPilot(false, 2.0, At, Never, At.AddMilliseconds(-60), pushed: true));
        Assert.True(AutopilotChange.Pushed(-0.2));
        Assert.False(AutopilotChange.Pushed(0.05));
    }

    [Fact]
    public void The_other_pilots_press_arriving_is_not()
    {
        Assert.False(AutopilotChange.ByPilot(true, 0.0, At, Never, At.AddMilliseconds(-60)));
        Assert.False(AutopilotChange.ByPilot(false, 2.0, At, At, At.AddMilliseconds(-60)));
    }

    [Fact]
    public void Never_changed_is_not() => Assert.False(AutopilotChange.ByPilot(true, 0.0, Never, Never, Never));

    [Theory]
    [InlineData("L:INI_ap1_on", "L:INI_ap2_on", "L:INI_AP1_BUTTON")]
    [InlineData("L:INI_ap2_on", "L:INI_ap1_on", "L:INI_AP2_BUTTON")]
    public void Names(string ap, string other, string button)
    {
        Assert.True(AutopilotChange.Is(ap));
        Assert.Equal(other, AutopilotChange.Other(ap));
        Assert.Equal(button, AutopilotChange.Button(ap));
        Assert.False(AutopilotChange.Is(button));
    }

    [Theory]
    [InlineData("1 (>L:INI_AP1_BUTTON)", "L:INI_AP1_BUTTON")]
    [InlineData("1 (>L:AP8_BUTTON)", "L:AP8_BUTTON")]
    [InlineData("0 (>L:INI_X)", null)]
    [InlineData("-1 (>L:INI_X)", null)]
    [InlineData("11 (>L:INI_X)", null)]
    [InlineData(null, null)]
    public void The_button_a_correction_presses(string? set, string? button) =>
        Assert.Equal(button, new Definition(true, "L:INI_ap1_on", set, null, true).Presses.FirstOrDefault());

    [Fact]
    public void A_correcting_press_is_not_sent_back()
    {
        var name = "L:TEST_" + Guid.NewGuid().ToString("N");
        Skip.Next(name, 1.0, press: true);
        Assert.True(Skip.Should(name, 1f));    // the flash the sim reports
        Assert.False(Skip.Should(name, 1f));   // this pilot's own, right after
    }

    [Theory]
    [InlineData("inibuilds-aircraft-a350", true)]
    [InlineData("inibuilds-a380", true)]
    [InlineData("inibuilds-aircraft-a380-800", true)]
    [InlineData("flybywire-aircraft-a380-842", false)]
    [InlineData("inibuilds-a340", true)]
    public void Only_the_ones_seen_in_flight(string aircraft, bool fits) => Assert.Equal(fits, AutopilotChange.Fits(aircraft));
}

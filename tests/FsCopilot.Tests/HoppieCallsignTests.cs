namespace FsCopilot.Tests;

using FsCopilot.Simulation;

public class HoppieCallsignTests
{
    [Theory]
    [InlineData("poll", "AFR12", true)]
    [InlineData("cpdlc", "AFR12", true)]
    [InlineData("poll", "BAW99", false)]
    [InlineData("telex", "BAW99", false)]
    [InlineData("peek", "BAW99", false)]
    [InlineData("inforeq", "BAW99", true)]
    [InlineData("ping", "", true)]
    public void The_other_pilot_gets_only_the_callsign_flown_here(string type, string from, bool may) =>
        Assert.Equal(may, HoppieSync.MayUse(new HoppieAsk(1, "B", from, "EGLL", type, ""), c => c == "AFR12"));
}

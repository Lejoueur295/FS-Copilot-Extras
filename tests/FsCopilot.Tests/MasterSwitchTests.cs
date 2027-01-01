namespace FsCopilot.Tests;

using FsCopilot.Simulation;

public class MasterSwitchTests
{
    [Fact]
    public void Taking_it_together_leaves_one_pilot_in_control()
    {
        Assert.True(MasterSwitch.Keeps("AAAA1111", "BBBB2222", 100));
        Assert.False(MasterSwitch.Keeps("BBBB2222", "AAAA1111", 100));
    }

    [Fact]
    public void Taking_it_later_always_works() => Assert.False(MasterSwitch.Keeps("AAAA1111", "BBBB2222", 1000));

    [Fact]
    public void Getting_it_back_is_no_clash() => Assert.False(MasterSwitch.Keeps("AAAA1111", "AAAA1111", 100));
}

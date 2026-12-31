namespace FsCopilot.Tests;

using FsCopilot.Simulation;

public class ButtonEdgeTests
{
    private const string Down = "116 (>L:P_trigger_VAL)", Up = "117 (>L:P_trigger_VAL)";

    [Fact]
    public void AKeyThatMovesSlowlyIsPressedOnce()
    {
        var e = new ButtonEdge();
        Assert.False(e.Own(Up, 0));                            // where it starts
        var sent = new[] { Up, Down, Down, Down, Down, Up, Up, Up }.Where((x, i) => e.Own(x, 10 + i * 20)).ToArray();
        Assert.Equal([Down, Up], sent);
    }

    [Fact]
    public void TheOtherPilotsPressIsNotSentBack()
    {
        var e = new ButtonEdge();
        e.Own(Up, 0);
        Assert.True(e.Peer(Down, 1000));
        Assert.False(e.Own(Up, 1020));                         // it starts to move here
        Assert.False(e.Own(Down, 1100));
        Assert.True(e.Peer(Up, 1150));
        Assert.False(e.Own(Down, 1200));
        Assert.False(e.Own(Up, 1400));
        Assert.True(e.Own(Down, 2000));                        // now this pilot
    }

    [Fact]
    public void TheSameKeyTwiceIsTwoPresses()
    {
        var e = new ButtonEdge();
        e.Own(Up, 0);
        Assert.True(e.Peer(Down, 100)); Assert.False(e.Peer(Down, 120)); Assert.True(e.Peer(Up, 200));
        Assert.True(e.Peer(Down, 300)); Assert.True(e.Peer(Up, 400));
    }
}

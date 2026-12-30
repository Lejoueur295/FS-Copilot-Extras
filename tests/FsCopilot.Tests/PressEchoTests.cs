using FsCopilot.Simulation;
using Xunit;

namespace FsCopilot.Tests;

// B: push buttons show a press the other pilot made (A380, seen in the sim 26 Dec 2026): it must not go back out.
public class PressEchoTests
{
    [Fact]
    public void AReceivedPressAndReleaseAreNotSentBackButTheNextOwnPressIs()
    {
        const string key = "B:TEST_PRESS_ECHO";
        for (var copy = 0; copy < 3; copy++) Skip.Next(key, 1);   // one press, over three routes
        Assert.True(Skip.Should(key, 1d));
        for (var copy = 0; copy < 3; copy++) Skip.Next(key, 0);
        Assert.True(Skip.Should(key, 0d));
        Assert.False(Skip.Should(key, 1d));   // this pilot's own press right after
        Assert.False(Skip.Should(key, 0d));
    }

    // A220: the button's own variable shows nothing of a press made from outside, so no echo ever comes.
    [Fact]
    public void TheOtherPilotsPressDoesNotSwallowThisPilotsPressASecondLater()
    {
        const string key = "L:TEST_PRESS_NO_ECHO", knob = "L:TEST_KNOB_ECHO";
        Skip.Next(key, 1d, press: true);
        Skip.Next(knob, 1d);
        Thread.Sleep(Skip.PressLife + TimeSpan.FromMilliseconds(150));
        Assert.False(Skip.Should(key, 1d));
        Assert.True(Skip.Should(knob, 1d));   // a value still may take longer
    }
}

using FsCopilot.Connection;
using FsCopilot.Simulation;

// A press and its release never reach the aircraft in the same frame, whatever the connection does.
public class PressPaceTests
{
    [Fact]
    public void APressAndReleaseThatArriveTogetherAreKeptApart()
    {
        var p = new PressPace();
        Assert.Equal(0, p.Wait(1.0, 1000));
        Assert.Equal(PressPace.Apart, p.Wait(0.0, 1000));
        Assert.Equal(2 * PressPace.Apart, p.Wait(1.0, 1000));          // the second press of the same key, right behind it
        Assert.Equal(3 * PressPace.Apart - 5, p.Wait(0.0, 1005));
        Assert.Equal(0, p.Wait(1.0, 5000));
        Assert.Equal(0, p.Wait(0.0, 5000 + PressPace.Apart));          // a normal press isn't held up
    }

    [Fact]
    public void LeversAndKnobsAreNotHeldUp()
    {
        var p = new PressPace();
        for (var i = 0; i < 20; i++) Assert.Equal(0, p.Wait(0.2 + i / 100.0, 1000 + i));
        Assert.Equal(0, p.Wait("text", 1100));
        // But nothing overtakes a value that waits.
        Assert.Equal(0, p.Wait(1.0, 2000));
        Assert.Equal(PressPace.Apart, p.Wait(0.0, 2000));
        Assert.True(p.Wait(0.5, 2010) >= PressPace.Apart - 10);
    }

    [Fact]
    public void AGuardDoesNotOvertakeItsButton()
    {
        var line = new PressPace.Line();
        PressPace guard = new(), button = new(), knob = new();
        int g1 = guard.Wait(1.0, 1000, line), b1 = button.Wait(1.0, 1000, line), b0 = button.Wait(0.0, 1000, line), g0 = guard.Wait(0.0, 1000, line);
        Assert.Equal((0, 0, PressPace.Apart), (g1, b1, b0));
        Assert.True(g0 > b0);
        Assert.True(knob.Wait(0.4, 1001, line) > g0 - 1);               // and what comes after that, after that
        Assert.Equal(0, knob.Wait(0.5, 1400, line));                    // nothing waits any more
    }

    [Theory]
    [InlineData("D:MAKER-PLANE:PublicData@16:double", "MAKER-PLANE:PublicData", 16, "double")]
    [InlineData("D:Some Area@4", "Some Area", 4, "double")]
    [InlineData("D:Area@115:bool", "Area", 115, "bool")]
    [InlineData("D:Area", null, 0, null)]
    [InlineData("D:Area@4:word", null, 0, null)]
    [InlineData("L:Area@4", null, 0, null)]
    public void PublishedData(string name, string? area, int at, string? type)
    {
        var p = SimClient.Published(name);
        if (area == null) { Assert.Null(p); return; }
        Assert.Equal((area, (uint)at, type), p!.Value);
    }

    [Fact]
    public void AnEventPressedTwiceIsTwoEchoes()
    {
        const string n = "K:TEST.Twice";
        Skip.Next(n); Skip.Next(n);
        Assert.True(Skip.Should(n, 1.0));
        Assert.True(Skip.Should(n, 1.0));
        Assert.False(Skip.Should(n, 1.0));
        var d = new Definition(true, "K:TEST.Twice", null, null);
        Assert.True(d.IsEvent);
        Assert.False(new Definition(true, "L:TEST", null, null).IsEvent);
        Assert.Equal(["K:A.B", "H:C"], d.Events("1 (>K:A.B) (>H:C) 2 (>L:D)"));
    }

    [Fact]
    public void AKnobThatJumpsPastTheTargetComesBack()
    {
        // Some knobs turn five at a time after many clicks: one click goes past, the next must bring it back.
        var k = new KnobChase(1, false);
        k.Want(210, 200, 0);
        Assert.Equal(KnobChase.Do.Click, k.Next(true, 200));
        Assert.False(k.Moved(207));
        Assert.Equal(KnobChase.Do.Click, k.Next(true, 400));
        Assert.False(k.Moved(214));                                    // our own click: not the pilot's hand
        Assert.Equal(KnobChase.Do.Click, k.Next(true, 600));
        Assert.False(k.Moved(210));
        Assert.Equal(KnobChase.Do.Reached, k.Next(true, 800));
        // The pilot's own hand against it still wins.
        k.Want(220, 210, 1000);
        Assert.True(k.Moved(205));
    }

    [Fact]
    public void Keys_that_write_the_time_never_share_a_frame()
    {
        var p = new PressPace(true);
        Assert.Equal(0, p.Wait(101.25, 1000));
        Assert.Equal(PressPace.Apart, p.Wait(101.35, 1000));
        Assert.Equal(0, p.Wait(102.0, 2000));
    }

    [Fact]
    public void A_word_typed_at_once_keeps_its_order()
    {
        var line = new PressPace.Line();
        PressPace e = new(true), g = new(true), l = new(true);
        int[] waits = [e.Wait(1.0, 1000, line), g.Wait(1.1, 1000, line), l.Wait(1.2, 1000, line), l.Wait(1.3, 1000, line)];
        for (var i = 1; i < waits.Length; i++) Assert.True(waits[i] >= waits[i - 1] + PressPace.KeysApart, string.Join(" ", waits));
        Assert.Equal(0, e.Wait(9.0, 9000, line));
    }
}

using FenixSync;

namespace FsCopilot.Tests;

// The Fenix cockpit counts: +1 on press, +1 on release. The first Discord version took every value above 0.5 for
// "held", so after one real mouse click no MCDU key and no correction was ever sent again.
public class KeyClicksTests
{
    static (int Clicks, bool Held) Play(params double[] values)
    {
        var k = new KeyClicks(1); int n = 0; long t = 1000; bool held = false;
        k.Read(0, 0, false, t, (_, _) => n++); k.Done();
        foreach (var v in values) held = k.Read(0, v, false, t += 50, (_, _) => n++);
        return (n, held);
    }

    [Fact] public void CockpitClicksAreAllNoticed() => Assert.Equal((3, false), Play(1, 1, 2, 2, 3, 4, 5, 6));
    [Fact] public void KeysWrittenOneThenZeroStillWork() => Assert.Equal((3, false), Play(1, 0, 1, 0, 1, 0));
    [Fact] public void AClickBetweenTwoReadingsIsNoticed() => Assert.Equal((2, false), Play(2, 4));
    [Fact] public void AHeldKeyIsHeldUntilReleased() { Assert.Equal((1, true), Play(1, 2, 3)); Assert.Equal((1, false), Play(1, 1, 1, 2)); }
    [Fact] public void AReloadedAircraftIsNotAClick() => Assert.Equal((3, false), Play(1, 2, 3, 4, 5, 6, 0));

    [Fact] public void TheFirstReadingIsNotAClick()
    {
        var k = new KeyClicks(1); int n = 0; k.Read(0, 8, false, 1000, (_, _) => n++); k.Done(); k.Read(0, 8, false, 1050, (_, _) => n++);
        Assert.Equal(0, n);
    }

    [Fact] public void KeysPressedForTheOtherPilotAreNotSentBackAndTheNextOwnClickIs()
    {
        var k = new KeyClicks(1); int n = 0; long t = 1000; double v = 6; k.Read(0, v, false, t, (_, _) => n++); k.Done();
        v = KeyClicks.Press(v); Assert.True(k.Read(0, v, true, t += 50, (_, _) => n++));
        v = KeyClicks.Release(v); Assert.False(k.Read(0, v, true, t += 50, (_, _) => n++));
        Assert.Equal(8, v); Assert.Equal(0, n);
        k.Read(0, 9, false, t += 50, (_, _) => n++); k.Read(0, 10, false, t += 50, (_, _) => n++);
        Assert.Equal(1, n);
    }

    [Theory, InlineData(2, "0 1"), InlineData(0, "1 0")]   // per MCDU, without it the order was the order of letting go
    public void ARealKeypadWhoseKeysOverlapKeepsTheOrder(int perMcdu, string want)
    {
        var k = new KeyClicks(4, perMcdu); var got = new List<int>(); long t = 1000; var v = new double[4];
        void All() { t += 30; for (int i = 0; i < 4; i++) k.Read(i, v[i], false, t, (j, _) => got.Add(j)); k.Done(); }
        All(); v[0]++; All(); v[1]++; All(); v[1]++; All(); v[0]++; All();
        Assert.Equal(want, string.Join(' ', got));
        got.Clear(); v[2]++; All(); v[0]++; All(); v[0]++; All(); v[2]++; All();   // two MCDUs don't disturb each other
        Assert.Equal("0 2", string.Join(' ', got));
    }

    [Fact] public void AKeyLeftPressedDoesNotStopTheCorrectionsForEver()
    {
        var k = new KeyClicks(1); k.Read(0, 0, false, 1000, (_, _) => { }); k.Done(); k.Read(0, 1, false, 2000, (_, _) => { });
        Assert.True(k.Held(0, 3000)); Assert.False(k.Held(0, 13000));
    }

    [Theory, InlineData(0, 1, 2), InlineData(5, 7, 8), InlineData(6, 7, 8)]
    public void PressIsOddAndReleaseIsEven(double from, double down, double up)
    { Assert.Equal(down, KeyClicks.Press(from)); Assert.Equal(up, KeyClicks.Release(down)); }
}

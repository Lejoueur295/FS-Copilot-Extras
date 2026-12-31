using FsCopilot.Simulation;

// A knob that only takes clicks, against a pretend aircraft that behaves like the A220: a click shows a moment
// later, and clicks too close to each other count as one.
public class KnobChaseTests
{
    private sealed class Aircraft(double value, double step, bool circle, int delay, int collapse, int loseEvery = 0)
    {
        public double Value = value;
        public int Clicks;
        public readonly List<double> SentBack = [];
        private readonly List<(long At, double By)> _coming = [];
        private long _last = -9999;

        public bool Run(KnobChase knob, double target, long from, int ms, Func<long, bool>? allowed = null, Action<long>? each = null)
        {
            for (var now = from; now < from + ms; now += 5)
            {
                each?.Invoke(now);
                foreach (var c in _coming.Where(c => c.At <= now).ToArray())
                {
                    _coming.Remove(c);
                    Turn(knob, c.By);
                }
                if (now % 25 != 0) continue;
                switch (knob.Next(allowed?.Invoke(now) ?? true, now))
                {
                    case KnobChase.Do.Click:
                        Clicks++;
                        if (now - _last < collapse || loseEvery > 0 && Clicks % loseEvery == 0) break;
                        _last = now;
                        var d = target - Value;
                        if (circle) d = (d + 540) % 360 - 180;
                        _coming.Add((now + delay, d > 0 ? step : -step));
                        break;
                    case KnobChase.Do.GaveUp: return false;
                }
            }
            return true;
        }

        public void Turn(KnobChase knob, double by)
        {
            Value += by;
            if (circle) Value = (Value + 360) % 360;
            if (knob.Moved(Value)) SentBack.Add(Value);
        }
    }

    [Theory]
    [InlineData(322, 340, 1, true, 60, 0)]
    [InlineData(355, 7, 1, true, 60, 0)]        // through north, the short way
    [InlineData(3, 351, 1, true, 60, 0)]
    [InlineData(200, 215, 1, false, 60, 3)]     // every third click lost
    [InlineData(200, 215, 1, false, 350, 0)]    // a slow PC
    [InlineData(0.78, 0.82, 0.01, false, 60, 0)]
    public void TurnsUntilItMatchesAndSendsNothingBack(double here, double there, double step, bool circle, int delay, int lose)
    {
        var knob = new KnobChase(step, circle);
        var a = new Aircraft(here, step, circle, delay, 80, lose);
        knob.Want(there, here, 0);
        Assert.True(a.Run(knob, there, 0, 15000));
        Assert.Equal(there, a.Value, 6);
        Assert.False(knob.Active);
        Assert.Empty(a.SentBack);
    }

    [Fact]
    public void ThePilotsOwnHandWinsOverTheClicks()
    {
        var knob = new KnobChase(1, false);
        var a = new Aircraft(200, 1, false, 60, 80);
        knob.Want(250, 200, 0);
        a.Run(knob, 250, 0, 1000, each: now => { if (now == 700) a.Turn(knob, -5); });
        Assert.False(knob.Active);
        Assert.NotEmpty(a.SentBack);
        Assert.InRange(a.Value, 195, 210);
    }

    [Fact]
    public void ItsOwnTurnIsSentWhenNothingIsClicked()
    {
        var knob = new KnobChase(1, true);
        Assert.True(knob.Moved(12));
        knob.Want(20, 20, 0);
        Assert.Equal(KnobChase.Do.Reached, knob.Next(true, 1000));
        Assert.True(knob.Moved(21));
    }

    [Fact]
    public void AModesOwnStartingValueIsNotThePilotsHand()
    {
        var knob = new KnobChase(100, false);
        Assert.False(knob.Moved(300, settled: false));     // the mode is off here
        knob.Want(700, 300, 0);
        Assert.False(knob.Moved(-1400, settled: false));   // it was just switched on from the other PC
        Assert.True(knob.Active);
        Assert.Equal(KnobChase.Do.Click, knob.Next(true, 500));
        Assert.False(knob.Moved(-1300, settled: false));
        Assert.True(knob.Moved(-1900));                    // later: the pilot
        Assert.False(knob.Active);
    }

    [Fact]
    public void WaitsForTheOtherButtonAndGivesUpWhenNothingHelps()
    {
        // The altimeter: no clicks while this side is still in standard.
        var knob = new KnobChase(0.3, false);
        var a = new Aircraft(1013.2, 0.3, false, 60, 80);
        knob.Want(1016.2, 1013.2, 0);
        Assert.True(a.Run(knob, 1016.2, 0, 900, _ => false));
        Assert.Equal(0, a.Clicks);
        Assert.True(a.Run(knob, 1016.2, 900, 3000));
        Assert.Equal(1016.2, a.Value, 6);

        var dead = new KnobChase(1, false);
        dead.Want(10, 0, 0);
        Assert.False(new Aircraft(0, 0, false, 60, 80, 1).Run(dead, 10, 0, 10000));
        Assert.False(dead.Active);
    }

    [Fact]
    public void ASwitchThatGlidesGetsOneClickPerPosition()
    {
        // 0, 10, 20: each click moves the goal by 10, the value follows in a third of a second.
        var knob = new KnobChase(10, false);
        double value = 0, goal = 0;
        var clicks = 0;
        knob.Want(10, 0, 0);
        for (long now = 0; now < 3000; now += 25)
        {
            if (value != goal) { value += Math.Sign(goal - value) * Math.Min(0.75, Math.Abs(goal - value)); Assert.False(knob.Moved(value, true, now)); }
            if (knob.Next(true, now) == KnobChase.Do.Click) { clicks++; goal += value < 10 ? 10 : -10; }
        }
        Assert.Equal((1, 10d), (clicks, value));
    }
}

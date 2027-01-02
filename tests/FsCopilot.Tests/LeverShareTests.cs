using FsCopilot.Simulation;
using Xunit;

namespace FsCopilot.Tests;

// Two PCs with a hardware lever each: whoever moved his last has it, and trembling hardware never counts.
public class LeverShareTests
{
    private sealed class Pc(bool inControl, double hardware, int seed, double travel)
    {
        public readonly LeverShare Lever = new(travel);
        private readonly System.Random _random = new(seed);
        public readonly bool InControl = inControl;
        public double Hardware = hardware, Aircraft = hardware;
        public int Takes;
        private double _reported = hardware;
        public bool Tremble = true;

        // The sim takes an axis when it changes, a trembling one changes all the time.
        public bool Axis(long now)
        {
            var at = Hardware + (Tremble && _random.Next(6) == 0 ? (_random.NextDouble() - 0.5) * 0.02 * travel : 0);
            if (at == _reported) return false;
            _reported = Aircraft = at;
            return See(now);
        }

        public bool Key(double to, long now) { Aircraft = to; return See(now); }
        private bool See(long now) { if (!Lever.Moved(Aircraft, true, now)) return false; Takes++; return true; }
        public void Hold(long now) { if (Lever.Hold() is { } to) { Aircraft = to; See(now); } }
    }

    private sealed class Crew
    {
        public readonly Pc A, B;
        private readonly Queue<(long At, Pc To, bool Turn, double Value)> _wire = new();
        private readonly int _delay;
        public long Now = 100000;

        public Crew(double a, double b, int seed, int delay, double travel)
        {
            (A, B, _delay) = (new(true, a, seed, travel), new(false, b, seed + 1000, travel), delay);
            foreach (var pc in new[] { A, B }) { pc.Lever.Moved(pc.Aircraft, false, Now); pc.Lever.Start(pc.InControl, Now); }
        }

        public void Run(int ms, Action<int>? each = null)
        {
            for (var t = 0; t < ms; t += 10, Now += 10)
            {
                each?.Invoke(t);
                while (_wire.Count > 0 && _wire.Peek().At <= Now)
                {
                    var (_, to, turn, value) = _wire.Dequeue();
                    if (turn) to.Lever.Taken((long)value, to.InControl, Now); else to.Lever.Heard(value, Now);
                }
                foreach (var (me, other) in new[] { (A, B), (B, A) })
                {
                    if (me.Axis(Now)) Say(me, other);
                    if (t % 50 == 0 && me.Lever is { Mine: true, Here: { } here }) _wire.Enqueue((Now + _delay, other, false, here));
                    if (t % 20 == 0) me.Hold(Now);
                }
            }
        }

        // A held lever that trembles is off for up to 20 ms: look just after it was put back.
        public (double A, double B) Look() { foreach (var pc in new[] { A, B }) pc.Hold(Now); return (A.Aircraft, B.Aircraft); }

        public void Say(Pc me, Pc other) => _wire.Enqueue((Now + _delay, other, true, me.Lever.Turn));
        public void Key(Pc me, Pc other, double to) { if (me.Key(to, Now)) Say(me, other); }
    }

    [Theory]
    [InlineData(1, 20)] [InlineData(100, 20)] [InlineData(45, 150)] [InlineData(3, 400)]
    public void TheLastOneWhoMovesHasIt(double travel, int delay)
    {
        for (var seed = 0; seed < 25; seed++)
        {
            var c = new Crew(0.8 * travel, 0, seed, delay, travel);
            c.Run(3000);
            Near(c, 0.8);                                                         // the pilot in control's, until somebody moves
            Assert.Equal((0, 0), (c.A.Takes, c.B.Takes));                         // trembling took nothing
            c.Run(2000, t => c.B.Hardware = travel * Math.Min(0.5, t / 2000.0));  // the other pilot, slowly
            c.Run(2000);
            Near(c, 0.5);
            Assert.Equal((0, 1), (c.A.Takes, c.B.Takes));
            c.Run(20000);
            Assert.Equal((0, 1), (c.A.Takes, c.B.Takes));                         // and it stays his
            c.Run(500, t => c.A.Hardware = travel * (0.8 - 0.6 * Math.Min(1, t / 400.0)));
            c.Run(2000);
            Near(c, 0.2);
            Assert.Equal((1, 1), (c.A.Takes, c.B.Takes));
        }

        void Near(Crew c, double at)
        {
            var (a, b) = c.Look();
            Assert.InRange(a / travel, at - 0.021, at + 0.021);
            Assert.InRange(b / travel, at - 0.021, at + 0.021);
        }
    }

    [Fact]
    public void AKeyPressOrTheMouseTakesItToo()
    {
        var c = new Crew(0.8, 0, 1, 50, 1);
        c.Run(3000);
        c.Key(c.B, c.A, 0.9);
        c.B.Tremble = false;
        c.Run(2000);
        Assert.Equal(0.9, c.A.Aircraft, 3);
        c.Key(c.A, c.B, 0);                 // idle at once
        c.A.Tremble = false;
        c.Run(2000);
        Assert.Equal((0, 0), (c.A.Aircraft, c.B.Aircraft));
    }

    [Fact]
    public void BothAtOnceEndUpTheSame()
    {
        for (var seed = 0; seed < 200; seed++)
        {
            var c = new Crew(0.5, 0.5, seed, 10 + seed, 1);
            c.Run(1000);
            c.Run(1000, t => { c.A.Hardware = 0.5 + 0.4 * Math.Min(1, t / 900.0); c.B.Hardware = 0.5 - 0.4 * Math.Min(1, Math.Max(0, t - seed) / 900.0); });
            c.Run(3000);
            Assert.True(c.A.Lever.Mine ^ c.B.Lever.Mine, $"seed {seed}: one has it");
            var (a, b) = c.Look();
            Assert.InRange(Math.Abs(a - b), 0, 0.025);
        }
    }

    [Fact]
    public void WhoeverIsInControlHasItWhenTheOtherIsGone()
    {
        var lever = new LeverShare(1);
        lever.Moved(0.5, false, 0);
        lever.Start(false, 0);
        lever.Heard(0.7, 1000);
        Assert.Equal(0.7, lever.Hold());
        Assert.False(lever.Orphan(true, 3900));
        Assert.False(lever.Orphan(false, 9000));
        Assert.True(lever.Orphan(true, 9000));
        Assert.True(lever.Mine && lever.Hold() is null);
    }

    [Fact]
    public void APassengerNeverTakesTheLevers()
    {
        var l = new LeverShare(1);
        l.Moved(0.2, false, 0);
        l.Start(false, 0);
        for (var t = 50; t < 3000; t += 50)
        {
            l.Heard(0.7, t);
            Assert.False(l.Moved(t % 100 == 0 ? 0.0 : 1.0, true, t, driven: t > 1500, passenger: true));
        }
        Assert.False(l.Mine);
        Assert.Equal(0.7, l.Hold());
    }

    // The autothrottle was on from the start, at 0.77: that isn't where this pilot's own lever stands.
    [Fact]
    public void AHandNearWhereTheAutothrottleHadTheLeverCounts()
    {
        var l = new LeverShare(1);
        l.Moved(0.77, true, 0, driven: true);
        l.Start(true, 10);
        l.Taken(1, false, 20);
        for (var t = 30; t < 2000; t += 50) { l.Heard(0.3, t); Assert.False(l.Moved(0.3, true, t, driven: true)); }
        Assert.False(l.Moved(0.5, true, 2010, driven: true));    // the first sight of his lever
        Assert.True(l.Moved(0.77, true, 2030, driven: true));    // and it moves
        Assert.Equal((true, 2L), (l.Mine, l.Turn));
    }

    // A 737 or C-17: the autothrottle drives the levers on both PCs, each a little differently, and the sims hang
    // now and then.
    [Theory]
    [InlineData(true)] [InlineData(false)]
    public void AnAutothrottleThatMovesTheLeversTakesNothing(bool canHold)
    {
        for (var seed = 0; seed < 50; seed++)
        {
            var (a, b, r) = (new LeverShare(1), new LeverShare(1), new System.Random(seed));
            double la = 0.8, lb = 0.8, hangs = 0;
            a.Moved(0.8, false, 0); b.Moved(0.3, false, 0); a.Start(true, 0); b.Start(false, 0);
            var takes = 0;
            for (var t = 0; t < 60000; t += 20)
            {
                var want = 0.6 + 0.25 * Math.Sin(t / 4000.0);
                la += Math.Clamp(want - la, -0.004, 0.004);
                lb += Math.Clamp(want + 0.06 * Math.Sin(t / 900.0 + seed) - lb, -0.004, 0.004);
                if (a.Moved(la, true, t, true)) takes++;
                if (t % 60 == 0) b.Heard(la, t);
                if (b.Moved(lb, true, t, true)) takes++;
                if (hangs-- <= 0) { if (r.Next(200) == 0) hangs = 12; else if (canHold && b.Hold() is { } to) lb = to; }
            }
            Assert.Equal(0, takes);
            // The other pilot's hand on the lever: he has it, also with the autothrottle on.
            Assert.True(b.Moved(la - 0.4, true, 60000, true));
            a.Taken(b.Turn, true, 60100);
            // The first one's hardware still stands at 0.8 and trembles there.
            a.Heard(la - 0.4, 60150);
            Assert.False(a.Moved(0.81, true, 60200));
        }
    }

    [Fact]
    public void ALeverThatGlidesToTheOtherPilotsPositionStaysHis()
    {
        var lever = new LeverShare(100);
        long now = 100000;
        lever.Moved(100, false, now);
        lever.Start(true, now);
        lever.Taken(1, true, now);
        lever.Heard(80, now + 5);
        foreach (var at in new[] { 97.0, 93, 88, 83, 80 }) Assert.False(lever.Moved(at, true, now += 30));
        Assert.False(lever.Mine);
        // his own hand still takes it
        for (var i = 0; i < 20; i++) lever.Heard(80, now += 100);
        Assert.True(lever.Moved(40, true, now + 10));
    }
}

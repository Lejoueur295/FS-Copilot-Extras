using FsCopilot.Audio;

/// <summary>A room made of numbers: what is played comes back later, quieter and with an echo of its own.</summary>
public class EchoCancellerTests
{
    private const int Hop = IntercomLine.Frame, Rate = IntercomLine.Rate;

    // Something like a voice: noise through a few resonances, in syllables with pauses.
    private static float[] Voice(int seed, int seconds, double loud = 0.2)
    {
        var random = new Random(seed);
        var s = new float[seconds * Rate];
        double a = 0, b = 0, level = 0, want = 0;
        for (var i = 0; i < s.Length; i++)
        {
            if (i % (Rate / 6) == 0) want = random.NextDouble() < 0.3 ? 0 : 0.4 + random.NextDouble();
            level += (want - level) * 0.002;
            var n = (random.NextDouble() * 2 - 1) * 0.2 + 1.7 * a - 0.8 * b;
            b = a; a = n;
            s[i] = (float)(n * level * loud * 0.6);
        }
        return s;
    }

    private static float[] Room(float[] played, int delayMs, int seed = 5)
    {
        var random = new Random(seed);
        var at = delayMs * Rate / 1000;
        var taps = Enumerable.Range(0, 60).Select(k => (At: at + k * 29, By: (float)((random.NextDouble() * 2 - 1) * 0.35 * Math.Exp(-k / 14.0)))).ToArray();
        var s = new float[played.Length];
        for (var i = 0; i < s.Length; i++) foreach (var (t, by) in taps) if (i >= t) s[i] += played[i - t] * by;
        return s;
    }

    private static float[] Run(EchoCanceller echo, float[] played, float[] mic)
    {
        var result = new List<float>();
        for (var i = 0; i + Hop <= mic.Length; i += Hop)
        {
            echo.Played(played.AsSpan(i, Hop));
            foreach (var f in echo.Clean(mic[i..(i + Hop)])) result.AddRange(f);
        }
        return result.ToArray();
    }

    private static double Power(float[] s, int fromSecond, int toSecond) => s.Skip(fromSecond * Rate).Take((toSecond - fromSecond) * Rate).Sum(x => (double)x * x) + 1e-12;
    private static double Db(double a, double b) => 10 * Math.Log10(a / b);

    [Theory]
    [InlineData(10)] [InlineData(90)] [InlineData(200)]
    public void TheOthersDontHearThemselves(int delayMs)
    {
        var played = Voice(1, 8);
        var mic = Room(played, delayMs);
        var left = Run(new(), played, mic);
        var gone = Db(Power(mic, 4, 7), Power(left, 4, 7));
        Assert.True(gone > 25, $"{gone:0.0} dB");
    }

    [Fact]
    public void WhoTalksOverThemIsStillHeard()
    {
        var played = Voice(1, 10); var me = Voice(2, 10);
        for (var i = 0; i < 5 * Rate; i++) me[i] = 0;
        var echo = Room(played, 90);
        var left = Run(new(), played, me.Zip(echo, (a, b) => a + b).ToArray());
        // One frame later than it came in.
        double same = 0;
        var late = Enumerable.Range(0, 3).Select(k => k * Hop).MaxBy(d => Math.Abs(Enumerable.Range(6 * Rate, 3 * Rate - 3 * Hop).Sum(i => (double)left[i] * me[i + d])));
        for (var i = 6 * Rate; i < 9 * Rate - 3 * Hop; i++) same += left[i] * me[i + late];
        var like = same / Math.Sqrt(Power(left, 6, 9) * Power(me, 6, 9));
        Assert.True(like > 0.85, $"like {like:0.00}");
        Assert.InRange(Db(Power(left, 6, 9), Power(me, 6, 9)), -5, 1.5);
    }

    [Fact]
    public void WithAHeadsetNothingChanges()
    {
        var me = Voice(2, 6);
        Assert.Equal(me[..(5 * Rate)], Run(new(), new float[me.Length], me)[..(5 * Rate)]);
        // The others talk, but the microphone doesn't hear them.
        var left = Run(new(), Voice(1, 6), me);
        Assert.InRange(Db(Power(left, 2, 5), Power(me, 2, 5)), -2, 0.5);
    }

    [Fact]
    public void ItLearnsAgainWhenTheRoomChanges()
    {
        var played = Voice(1, 14);
        var mic = Room(played, 90)[..(6 * Rate)].Concat(Room(played, 60, seed: 9)[(6 * Rate)..]).ToArray();
        var left = Run(new(), played, mic);
        Assert.True(Db(Power(mic, 10, 13), Power(left, 10, 13)) > 18);
    }

    [Fact]
    public void NothingPlayedIsNoReasonToWait()
    {
        // The output was pulled out: the microphone goes on.
        var echo = new EchoCanceller();
        var n = 0;
        for (var i = 0; i < 50; i++) n += echo.Clean(new float[Hop]).Count();
        Assert.InRange(n, 45, 50);
    }

    [Fact]
    public void ItIsFastEnough()
    {
        var played = Voice(1, 10);
        var mic = Room(played, 90);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Run(new(), played, mic);
        Assert.True(clock.ElapsedMilliseconds < 2500, $"{clock.ElapsedMilliseconds} ms for 10 s");
    }
}

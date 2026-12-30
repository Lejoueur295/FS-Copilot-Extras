using FenixSync;

namespace FsCopilot.Tests;

public class FcuHandsTests
{
    static List<(int C, double V)> Run(double[] counts, params (int C, int D)[] jobs)
    {
        var made = new List<(int, double)>(); var h = new FcuHands((c, v) => { made.Add((c, v)); counts[c] = v; });
        foreach (var (c, d) in jobs) h.Add(c, d);
        for (int f = 0; f < 400; f++) h.Step(counts, f, f * 20);
        return made;
    }
    static double[] At(int c, double v) { var a = new double[Fcu.Controls.Length]; a[c] = v; return a; }

    [Fact] public void AKnobMovesFromItsOwnCount() => Assert.Equal([(1, -13.0)], Run(At(1, 7), (1, -20)));
    [Fact] public void TurnsThatWaitAreMadeTogether() => Assert.Equal([(0, 9.0)], Run(At(0, 4), (0, 3), (0, 2)));
    [Fact] public void APullAddsOneAndAPushTakesOne() { Assert.Equal([(7, 4.0)], Run(At(7, 3), (7, 1))); Assert.Equal([(7, 2.0)], Run(At(7, 3), (7, -1))); }
    [Fact] public void TwoPullsAreTwoMoves() => Assert.Equal([(6, 1.0), (6, 2.0)], Run(At(6, 0), (6, 2)));
    [Fact] public void AButtonIsPressedAndReleased() => Assert.Equal([(12, 7.0), (12, 8.0)], Run(At(12, 6), (12, 1)));
    [Fact] public void TheOrderIsKept() => Assert.Equal([(14, 0.0), (2, 5.0), (14, 1.0)], Run(At(14, 1), (14, 1), (2, 5), (14, 2)));
}

using FenixSync;

namespace FsCopilot.Tests;

// Screens as the real Fenix 3.0.0.8462 showed them (27 Dec 2026, LFPG-EGLL).
public class RouteTests
{
    const string Head = "        TIME  SPD/ALT   ", D = "---F-PLN DISCONTINUITY--", E = "------END OF F-PLN------", N = "-----NO ALTN F-PLN------", Gap = "                        ";
    static string W(string w) => $"{w,-7} ----  ---/ -----";
    static Route Page(string title, bool tmpy, params string[] rows)
    {
        var l = Enumerable.Repeat(Gap, 12).ToArray(); l[0] = Head; for (int i = 0; i < rows.Length; i++) l[i * 2 + 1] = rows[i];
        l[10] = tmpy ? " TMPY              TMPY " : " DEST   TIME  DIST  EFOB"; l[11] = tmpy ? "\u00a2ERASE           INSERT*" : "EGLL    ----  ---- -----";
        return Route.Read(title, l)!;
    }
    static readonly Route Plain = Page("FROM", false, W("LFPG"), D, W("EGLL"), E, N), WithCln = Page("TMPY", true, D, W("CLN"), D, W("EGLL"), E),
        Both = Page("TMPY", true, W("CLN"), W("DVR"), D, W("EGLL"), E), Inserted = Page("", false, W("CLN"), W("DVR"), D, W("EGLL"), E), Joined = Page("TMPY", true, W("CLN"), W("DVR"), W("EGLL"), E, N);

    [Fact] public void ReadsTheRealPages()
    {
        Assert.Equal(["LFPG", Route.Disc, "EGLL", Route.End, Route.End], Plain.All); Assert.False(Plain.Tmpy); Assert.True(WithCln.Tmpy);
        Assert.Null(Route.Read("INIT", Enumerable.Repeat(Gap, 12).ToArray())); Assert.Null(Route.Read("SEC F-PLN", [Head, .. Enumerable.Repeat(Gap, 11)]));
        Assert.Equal(["DVR"], Page("", false, "(T/C)   ----  ---/ -----", W("DVR"), "PPOS    ----  ---/ -----").All);
    }
    [Fact] public void TheRealChangesAreRecognised()
    {
        var a = Plain.Pressed("LSK3L", "CLN")!; Assert.True(Plain.Took(a, WithCln)); Assert.False(Plain.Took(a, Plain));
        var b = WithCln.Pressed("LSK3L", "DVR")!; Assert.True(b.AtDisc); Assert.True(WithCln.Took(b, Both));
        Assert.True(Both.Took(Both.Pressed("LSK6R", "")!, Inserted)); Assert.True(Inserted.Took(Inserted.Pressed("LSK3L", "CLR")!, Joined));
        Assert.Null(Plain.Pressed("LSK3L", "")); Assert.Null(Plain.Pressed("LSK3R", "250/FL100")); Assert.Null(Plain.Pressed("LSK6R", "")); Assert.Null(Plain.Pressed("LSK4L", "DVR"));
    }
    [Fact] public void AMissingWaypointGoesToTheRightLine()
    {
        var e = Plain.Pressed("LSK3L", "CLN")!; var (what, edit, lsk) = Plain.Compare(WithCln.All, true, [e]);
        Assert.Equal((Route.Answer.Repeat, e, "LSK3L"), (what, edit, lsk));
        var scrolled = Page("", false, D, W("EGLL"), E, N); Assert.NotEqual(Route.Answer.Repeat, scrolled.Compare(WithCln.All, true, [e]).What);   // LFPG not on screen: not sure
    }
    [Fact] public void TwoMissingChangesAreRepeatedInOrder()
    {
        RouteEdit[] m = [Plain.Pressed("LSK3L", "CLN")!, WithCln.Pressed("LSK3L", "DVR")!];
        Assert.Same(m[0], Plain.Compare(Both.All, true, m).Edit); Assert.Same(m[1], WithCln.Compare(Both.All, true, m).Edit); Assert.Equal(Route.Answer.Same, Both.Compare(Both.All, true, m).What);
    }
    [Fact] public void InsertAndDiscontinuity()
    {
        var t = Both.Pressed("LSK6R", "")!; Assert.Equal((Route.Answer.Repeat, t, "LSK6R"), Both.Compare(Inserted.All, false, [t])); Assert.Equal(Route.Answer.Differs, Both.Compare(Inserted.All, false, []).What);
        var c = Inserted.Pressed("LSK3L", "CLR")!; Assert.Equal((Route.Answer.Repeat, c, "LSK3L"), Inserted.Compare(Joined.All, true, [c]));
    }
    [Fact] public void ACorrectRouteIsNeverTouched()
    {
        var other = Page("FROM", false, W("LFPG"), D, W("ABB"), W("EGLL"), E); var old = Plain.Pressed("LSK3L", "CLN")!;
        Assert.Equal(Route.Answer.Differs, Plain.Compare(other.All, false, [old]).What); Assert.Equal(Route.Answer.Differs, Plain.Compare(other.All, false, []).What);
        Assert.Equal(Route.Answer.Same, Plain.Compare(Plain.All, false, [old]).What);
        var twice = Page("", false, W("DVR"), W("EGLL"), W("DVR"), W("EGLL"), E); Assert.NotEqual(Route.Answer.Repeat, twice.Compare(other.All, false, [new RouteEdit { Kind = "I", Text = "ABB", Prev = "DVR", Next = "EGLL" }]).What);
    }
}

public class KeyPressTests
{
    static (List<double> Written, bool Failed, double End) Run(double start, Func<int, double, bool> takes, double pilotAt = -1)
    {
        double v = start; var w = new List<double>(); int n = 0; var k = new KeyPress(start, 80, x => { w.Add(x); if (takes(++n, x)) v = x; });
        long t = 0; for (long f = 0; f < 400; f++, t += 20) { if (f == pilotAt) v++; if (k.Step(v, f, t)) return (w, k.Failed, v); }
        throw new Exception("never finished");
    }
    [Fact] public void CountsOnFromTheCockpitsValue() { var r = Run(6, (_, _) => true); Assert.Equal([7, 8], r.Written); Assert.False(r.Failed); }
    [Fact] public void ALostPressIsMadeAgain() { var r = Run(0, (n, _) => n != 1); Assert.Equal([1, 1, 2], r.Written); Assert.Equal(2, r.End); Assert.False(r.Failed); }
    [Fact] public void ALostReleaseIsMadeAgain() { var r = Run(0, (n, _) => n != 2); Assert.Equal([1, 2, 2], r.Written); Assert.Equal(2, r.End); Assert.False(r.Failed); }
    [Fact] public void StopsAfterThreeTries() { var r = Run(0, (_, _) => false); Assert.Equal([1, 1, 1], r.Written); Assert.True(r.Failed); }
    [Fact] public void ThePilotsClickAtTheSameMomentDoesNotLeaveItPressed() { var r = Run(0, (_, _) => true, 2); Assert.False(r.Failed); Assert.Equal(0, r.End % 2); }
}

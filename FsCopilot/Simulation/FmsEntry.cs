namespace FsCopilot.Simulation;

// A safety net for values typed into the FMS. The clicks and keys do the work, when a value still differs at the
// check, the entry made last wins.
public static class FmsEntry
{
    public enum Fix { Leave, Take, Send }

    // An entry changes its value this soon after the click or key that made it.
    public static readonly TimeSpan After = TimeSpan.FromSeconds(3);
    // The value may be seen just before the click that changed it's.
    public static readonly TimeSpan Before = TimeSpan.FromMilliseconds(500);
    // Written this often without taking: the aircraft doesn't accept it, so it's left alone.
    public const int MaxTries = 2;

    // When this pilot made the entry, or MinValue when the change was the other pilot's replayed one or the
    // aircraft's own (a reload, a value it works out): then the older claim is gone too.
    public static DateTime Claim(DateTime changed, DateTime ownGesture, DateTime replayed)
    {
        if (ownGesture > changed + Before || changed - ownGesture > After) return DateTime.MinValue;
        // Both pilots at work: it belongs to whoever acted last before it.
        return replayed <= changed + Before && replayed >= ownGesture ? DateTime.MinValue : changed;
    }

    // Nobody known to have made it: left as it's, only logged.
    public static Fix Decide(DateTime mine, DateTime theirs) =>
        mine == theirs ? Fix.Leave : mine > theirs ? Fix.Send : Fix.Take;

    public static bool Same(object a, object b)
    {
        try
        {
            double x = Convert.ToDouble(a, System.Globalization.CultureInfo.InvariantCulture),
                y = Convert.ToDouble(b, System.Globalization.CultureInfo.InvariantCulture);
            return Math.Abs(x - y) <= Math.Max(0.0005, Math.Abs(y) * 0.000001);
        }
        catch (Exception) { return Equals(a, b); }
    }
}

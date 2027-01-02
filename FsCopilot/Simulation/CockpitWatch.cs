namespace FsCopilot.Simulation;

/// <summary>
/// What the running simulator adds to a draft: variables are watched while somebody clicks the switches one after the other.
/// Knows nothing of the simulator itself: it is told what changed, and when.
/// </summary>
internal sealed class CockpitWatch(Func<string, bool> known)
{
    /// <summary>Everything that changes within this time belongs to the same click.</summary>
    internal const double Apart = 0.6, AtOnce = 0.06;
    private const int MostAtOnce = 3;

    /// <summary>One click: the switches of the draft in it, the input events, what changed in the first moment, and what followed.</summary>
    internal sealed class Click(double at)
    {
        public readonly double At = at;
        public double Last = at;
        public readonly List<string> Known = [], Events = [], First = [], Later = [];
    }

    private readonly Dictionary<string, double> _last = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _alone = new(StringComparer.OrdinalIgnoreCase);
    private bool _started;
    public readonly List<Click> Clicks = [];
    /// <summary>Changes with nobody touching anything: clocks, needles, the sun.</summary>
    public IReadOnlyCollection<string> Alone => _alone;

    /// <summary>The time with hands off is over: what changes from now on was somebody.</summary>
    public void Start() => _started = true;

    /// <summary>True when it is news: a switch the draft doesn't have.</summary>
    public bool Change(string name, double value, double seconds)
    {
        var first = !_last.TryGetValue(name, out var before);
        _last[name] = value;
        // A variable's first value is only how it was. An event is told when it happens, so its first is a click already.
        if (first ? !_started || !name.StartsWith("B:", StringComparison.OrdinalIgnoreCase) : before.Equals(value)) return false;
        if (!_started) { _alone.Add(name); return false; }
        if (_alone.Contains(name)) return false;
        var click = Clicks.Count > 0 && seconds - Clicks[^1].Last < Apart ? Clicks[^1] : null;
        if (click is null) Clicks.Add(click = new(seconds));
        click.Last = seconds;
        var into = known(name) ? click.Known : name.StartsWith("B:", StringComparison.OrdinalIgnoreCase) ? click.Events : seconds - click.At <= AtOnce ? click.First : click.Later;
        if (into.Contains(name, StringComparer.OrdinalIgnoreCase)) return false;
        into.Add(name);
        return into != click.Known;
    }

    /// <summary>
    /// Variables that are a switch: they changed first, with hardly anything else, and never when a known switch was clicked (then
    /// they are what the switch does: a lamp, a pump). The second list is the others that changed first, for somebody to look through.
    /// </summary>
    public (List<string> Sure, List<string> Maybe) Found()
    {
        var does = Clicks.Where(c => c.Known.Count > 0).SelectMany(c => c.First.Concat(c.Later)).Concat(Clicks.SelectMany(c => c.Later)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var fresh = Clicks.Where(c => c.Known.Count == 0).ToArray();
        var sure = fresh.Where(c => c.First.Count <= MostAtOnce).SelectMany(c => c.First).Where(n => !does.Contains(n)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return (sure, fresh.SelectMany(c => c.First).Except(sure, StringComparer.OrdinalIgnoreCase).ToList());
    }

    /// <summary>Input events that were clicked with no switch of the draft in the same moment, each with what it changed first.</summary>
    public Dictionary<string, string[]> Events()
    {
        var found = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in Clicks.Where(c => c.Known.Count == 0)) foreach (var e in c.Events) found.TryAdd(e, [.. c.First.Take(MostAtOnce)]);
        return found;
    }

    /// <summary>
    /// Which of two numbers turns a switch up: one is sent, and where the switch went says it. It is put back with the other one.
    /// Null: nothing moved. Back is false when it isn't where it was before.
    /// </summary>
    internal static (double Up, double Down, bool Back)? Direction(double one, double other, Func<double> position, Func<double, double?> send)
    {
        var start = position();
        foreach (var (a, b) in new[] { (one, other), (other, one) })
        {
            // At its end already? Then the other number moves it.
            if (send(a) is not { } moved || moved.Equals(start)) continue;
            if (!position().Equals(start)) send(b);
            var back = Math.Abs(position() - start) < 0.01;
            return moved > start ? (a, b, back) : (b, a, back);
        }
        return null;
    }
}

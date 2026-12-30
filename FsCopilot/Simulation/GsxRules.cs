namespace FsCopilot.Simulation;

using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

// What GSX's options mean, without GSX or the network: who sends, who follows, what is repaired.
internal static class GsxRules
{
    // Every service GSX has (appendix B of its manual), with the name the window shows.
    public static readonly (string Id, string Name)[] Services =
    [
        ("Boarding", "Boarding"), ("Deboarding", "Deboarding"), ("Refueling", "Refueling"), ("Catering", "Catering"),
        ("Water", "Water"), ("Lavatory", "Lavatory"), ("Cleaning", "Cleaning"), ("GPU", "Ground power (GPU)"),
        ("OperateStairs", "Stairs"), ("OperateJetways", "Jetways"), ("DeIce", "De-icing")
    ];

    public static bool Sends(GsxWho who, bool host, bool inControl) => who switch
    {
        GsxWho.Host => host,
        GsxWho.InControl => inControl,
        GsxWho.FollowOnly => false,
        _ => true
    };

    public static bool Follows(GsxWho who, bool host, bool inControl) => who switch
    {
        GsxWho.Host => !host,
        GsxWho.InControl => !inControl,
        GsxWho.SendOnly => false,
        _ => true
    };

    public static bool SendsFinish(GsxFinish finish, bool host, bool inControl) => finish switch
    {
        GsxFinish.Host => host, GsxFinish.InControl => inControl, GsxFinish.Off => false, _ => true
    };

    public static bool FollowsFinish(GsxFinish finish, bool host, bool inControl) => finish switch
    {
        GsxFinish.Host => !host, GsxFinish.InControl => !inControl, GsxFinish.Off => false, _ => true
    };

    // Own tugs: whether each aircraft is left to its own tug now. Never off the ground or while taxiing: GSX's
    // state can stay behind, and the position must not.
    public static bool Loose(bool bothWantIt, bool pushingHere, bool pushingThere, TimeSpan sinceOneFinished,
        TimeSpan wait, bool onGround, double groundSpeed)
    {
        if (!bothWantIt || !onGround || groundSpeed > TaxiSpeed) return false;
        if (pushingHere && pushingThere) return true;
        return (pushingHere || pushingThere) && sinceOneFinished < wait;
    }

    // Knots. A tug stays well below it.
    public const double TaxiSpeed = 12;

    // The service a line of the services menu asks for, or null. By its words, as Hurfi's package does: the menu
    // only gives text.
    public static string? ServiceOf(string line)
    {
        var l = Norm(line).ToLowerInvariant();
        foreach (var (id, words) in Lines)
            if (words.Any(l.Contains)) return id;
        return null;
    }

    private static readonly (string Id, string[] Words)[] Lines =
    [
        ("Deboarding", ["deboarding"]), ("Boarding", ["request boarding", "boarding"]), ("Refueling", ["refuel", "request fuel"]),
        ("Catering", ["catering"]), ("Water", ["water service", "request water"]), ("Lavatory", ["lavatory", "waste service"]),
        ("Cleaning", ["cleaning"]), ("GPU", ["gpu", "ground power"]), ("OperateStairs", ["operate stairs"]),
        ("OperateJetways", ["operate jetway"]), ("DeIce", ["de-ic", "deic"])
    ];

    private static readonly Regex Spaces = new(@"\s+", RegexOptions.Compiled);
    public static string Norm(string? s) => Spaces.Replace(s ?? "", " ").Trim();
    public static bool Same(string? a, string? b) => string.Equals(Norm(a), Norm(b), StringComparison.OrdinalIgnoreCase);
}

// A gate as GSX names it. The three names aren't always all there, nor the same on both PCs.
internal sealed record GsxGate(string Airport, string UiName, string UiGateName, string BglName)
{
    private const char Separator = '\u001f';

    public string[] Names => new[] { BglName, UiName, UiGateName }.Where(n => n.Length > 0)
        .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    // The sim's own name decides when both know it: two stands can show the same label.
    public bool Is(GsxGate other)
    {
        if (!GsxRules.Same(Airport, other.Airport)) return false;
        foreach (var (a, b) in new[] { (BglName, other.BglName), (UiName, other.UiName), (UiGateName, other.UiGateName) })
            if (a.Length > 0 && b.Length > 0) return GsxRules.Same(a, b);
        return false;
    }

    public string Pack() => string.Join(Separator, Airport, UiName, UiGateName, BglName);

    public static GsxGate? Unpack(string text)
    {
        var p = text.Split(Separator);
        return p.Length == 4 && p[0].Length is > 0 and <= 8 && p.All(x => x.Length <= 256) && p.Skip(1).Any(x => x.Length > 0)
            ? new GsxGate(p[0], p[1], p[2], p[3]) : null;
    }
}

/// <summary>One GSX as the other PC sees it, sent every few seconds.</summary>
/// <param name="Hold">This PC wants the position shared now, tug or not: it taxis, or its pilot asked for it.</param>
internal sealed record GsxState(string Airport, string Gate, bool OwnTugs, bool Hold, GsxServiceState[] Services)
{
    public string Pack() => JsonSerializer.Serialize(this, GsxStateContext.Default.GsxState);

    public static GsxState? Unpack(string text)
    {
        if (text.Length > 16_384) return null;
        try
        {
            var s = JsonSerializer.Deserialize(text, GsxStateContext.Default.GsxState);
            return s is { Airport: not null, Gate: not null, Services: not null } && s.Services.Length <= 64
                   && s.Services.All(x => x is { Id.Length: > 0 and <= 80 }) ? s : null;
        }
        catch (JsonException) { return null; }
    }

    public int Raw(string id) => Services.FirstOrDefault(s => s.Id == id)?.Raw ?? 0;
}

/// <param name="Cycle">Times it was seen starting there: 0 for one that ran before FS Copilot looked.</param>
internal sealed record GsxServiceState(string Id, int Raw, int Cycle);

[JsonSerializable(typeof(GsxState))]
internal partial class GsxStateContext : JsonSerializerContext;

// Finds a service that runs on the other PC and is missing here, although its request was sent once. The rules are
// Hurfi's (GSX-GitHub-Source-Package, GsxServiceReconciliation.cs, MIT licence): the same airport and gate on both
// PCs, five seconds of patience, one repair at a time, three tries per service, thirty seconds apart, never while
// a GSX menu is open here, and a service that was finished is never started again.
internal sealed class GsxRepairs
{
    private static readonly long Grace = 5_000, Again = 30_000;
    private const int Tries = 3;

    private readonly Dictionary<string, long> _since = new();
    private readonly Dictionary<string, (long Last, int Count)> _tried = new();

    public sealed record Repair(string Service, bool Finish);

    public Repair? Next(GsxState other, GsxState here, Func<string, bool> canTrigger, Func<string, bool> skip,
        bool finish, bool menuOpen, long now)
    {
        if (menuOpen) return null;
        if (here.Airport.Length == 0 || here.Gate.Length == 0
            || !GsxRules.Same(here.Airport, other.Airport) || !GsxRules.Same(here.Gate, other.Gate)) { Reset(); return null; }

        var live = new HashSet<string>();
        Repair? found = null;
        foreach (var theirs in other.Services)
        {
            var own = here.Raw(theirs.Id);
            if (own == 0 || skip(theirs.Id)) continue;
            bool done;
            if (theirs.Raw is 4 or 5 or 7 && own == 1 && canTrigger(theirs.Id)) done = false;
            else if (finish && theirs.Raw == 6 && theirs.Cycle > 0 && own is 4 or 5) done = true;
            else continue;

            var key = $"{theirs.Id}:{theirs.Cycle}:{done}";
            live.Add(key);
            if (!_since.TryGetValue(key, out var since)) _since[key] = since = now;
            var (last, count) = _tried.GetValueOrDefault(key, (long.MinValue / 2, 0));
            if (found is not null || now - since < Grace || count >= Tries || now - last < Again) continue;
            _tried[key] = (now, count + 1);
            found = new Repair(theirs.Id, done);
        }
        foreach (var gone in _since.Keys.Where(k => !live.Contains(k)).ToArray()) _since.Remove(gone);
        return found;
    }

    public void Reset() { _since.Clear(); _tried.Clear(); }
}

// Own tugs: true while each aircraft is left to its own tug, so no position is sent or taken.
public sealed class GsxTug
{
    private readonly BehaviorSubject<bool> _loose = new(false);
    public bool Loose => _loose.Value;
    public IObservable<bool> Changes => _loose.DistinctUntilChanged();

    internal void Set(bool loose)
    {
        if (_loose.Value == loose) return;
        Log.Information("[GSX] {What}", loose
            ? "Pushback: each aircraft follows its own tug, the position is not shared"
            : "Pushback over: the position is shared again");
        _loose.OnNext(loose);
    }
}

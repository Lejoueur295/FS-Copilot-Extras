namespace FsCopilot.Network;

/// <summary>
/// Several routes lead to the same pilot: which one carries the messages. When they connect, each gets a short test;
/// the one that loses the fewest messages is taken, and of equally good ones the one with the shortest ping.
/// </summary>
public static class Routes
{
    // A route not heard from for this long (ms) is left for another one. Every route is pinged twice a second.
    public const int Quiet = 2000;

    /// <param name="Id">The route.</param>
    /// <param name="QuietMs">Since it was last heard from.</param>
    /// <param name="Score">Its test, or null when it had none yet.</param>
    public readonly record struct Route(int Id, int QuietMs, Score? Score);

    public readonly record struct Score(int Lost, int PingMs);

    /// <summary>
    /// The route used last, as long as it answers. Else the best one that does: fewest lost, then the shortest ping;
    /// routes without a test come after those with one. When none answers, the one heard from last.
    /// </summary>
    public static int Pick(IReadOnlyList<Route> routes, int? last)
    {
        foreach (var r in routes)
            if (r.Id == last && r.QuietMs < Quiet) return r.Id;
        var alive = routes.Where(r => r.QuietMs < Quiet).ToArray();
        return alive.Length > 0 ? Best(alive) : routes.OrderBy(r => r.QuietMs).ThenBy(r => r.Id).First().Id;
    }

    public static int Best(IReadOnlyList<Route> routes) => routes
        .OrderBy(r => r.Score?.Lost ?? int.MaxValue)
        .ThenBy(r => r.Score?.PingMs ?? int.MaxValue)
        .ThenBy(r => r.Id).First().Id;
}

// One test of all routes to a pilot: short messages the other PC sends straight back.
internal sealed class RouteTest(byte id, IReadOnlyCollection<int> routes, long now)
{
    public const int Count = 40;
    private const int EveryMs = 25;
    private const int WaitMs = 1200;

    private readonly Dictionary<int, List<long>> _back = routes.ToDictionary(r => r, _ => new List<long>());
    private readonly HashSet<(int Route, byte N)> _seen = [];
    private readonly long[] _sentAt = new long[Count];

    public byte Id => id;
    public int Sent { get; private set; }

    // The numbers of the test messages to send now, on every route.
    public IEnumerable<byte> Due(long at)
    {
        while (Sent < Count && at - now >= Sent * EveryMs)
        {
            _sentAt[Sent] = at;
            yield return (byte)Sent++;
        }
    }

    public void Back(int route, byte n, long at)
    {
        if (n < Sent && _back.TryGetValue(route, out var trips) && _seen.Add((route, n))) trips.Add(at - _sentAt[n]);
    }

    public bool Done(long at) => Sent == Count && (_back.Values.All(t => t.Count == Count) || at - _sentAt[Count - 1] > WaitMs);

    public int Lost(int route) => _back.TryGetValue(route, out var trips) ? Count - trips.Count : Count;

    // The middle one of all round trips, in ms.
    public int Trip(int route) => _back.TryGetValue(route, out var trips) && trips.Count > 0 ? (int)trips.Order().ElementAt(trips.Count / 2) : int.MaxValue;
}

// The numbers already received from one pilot's app: a message sent again over another route counts once.
internal sealed class Received
{
    private const int Remembered = 16384;
    private readonly HashSet<uint> _numbers = [];
    private readonly Queue<uint> _order = new();

    // False when this message was received before.
    public bool IsNew(uint number)
    {
        if (!_numbers.Add(number)) return false;
        _order.Enqueue(number);
        if (_order.Count > Remembered) _numbers.Remove(_order.Dequeue());
        return true;
    }
}

namespace FsCopilot.Simulation;

// A key that moves slowly (the iFly: 0, 5.25, 10 and back) says "pressed" at every step of the way. Only the change
// from released to pressed counts, once. What the key here does because the other pilot pressed theirs isn't sent back.
internal sealed class ButtonEdge
{
    internal const int Quiet = 700;
    private readonly object _gate = new();
    private string? _last;
    private long _peer = long.MinValue / 2;

    // Only lines that press a number on a panel and don't look at where the key is here.
    public static bool Fits(Definition def) =>
        def.Shared && !def.Chased && !def.Repair && def.SetText is { } set && set.Contains("_trigger_VAL)", StringComparison.Ordinal)
        && !set.Contains("current", StringComparison.Ordinal);

    /// <summary>The key here moved. True: tell the other pilot.</summary>
    public bool Own(string? press, long now)
    {
        lock (_gate)
        {
            if (now - _peer < Quiet) return false;
            press ??= "";
            var send = _last != null && press != _last;
            _last = press;
            return send;
        }
    }

    /// <summary>The other pilot's key moved. True: do it here too.</summary>
    public bool Peer(string? press, long now)
    {
        lock (_gate)
        {
            _peer = now;
            press ??= "";
            if (press == _last) return false;
            _last = press;
            return true;
        }
    }
}

namespace FsCopilot.Simulation;

// Whose keys led to a value: a flight computer entry shows up on both PCs, on the other one because the keys were
// pressed there too. If one of them got lost, the value there is wrong, comes last, and must not be taken for that
// pilot's own.
public sealed class KeyTurns
{
    // An entry shows this long after its last key at the latest.
    private const long Shows = 5000;

    private sealed class Turn { public long Own = long.MinValue / 2, Peer = long.MinValue / 2; }
    private readonly ConcurrentDictionary<string, Turn> _turns = new(StringComparer.OrdinalIgnoreCase);

    public void Watch(string keys) => _turns.GetOrAdd(keys, _ => new());
    public void Clear() => _turns.Clear();

    public void Pressed(string name, bool own, long now)
    {
        foreach (var (keys, turn) in _turns)
            if (name.StartsWith(keys, StringComparison.OrdinalIgnoreCase))
                if (own) Interlocked.Exchange(ref turn.Own, now); else Interlocked.Exchange(ref turn.Peer, now);
    }

    // What changes now comes from the other pilot's keys.
    public bool Theirs(string keys, long now) =>
        _turns.TryGetValue(keys, out var t) && Interlocked.Read(ref t.Peer) is var peer && peer > Interlocked.Read(ref t.Own) && now - peer < Shows;

    // How long ago either pilot pressed one.
    public long Quiet(string keys, long now) =>
        _turns.TryGetValue(keys, out var t) ? now - Math.Max(Interlocked.Read(ref t.Own), Interlocked.Read(ref t.Peer)) : long.MaxValue;
}

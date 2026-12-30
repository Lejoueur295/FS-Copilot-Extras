namespace FsCopilot.Simulation;

using Connection;

// How this pilot typed the FMS fields: the click that opened the field and the keys up to ENTER, kept under the
// field's name. The FMS ignores a written value, so a field that stays different is put right by typing it again
// on the other PC, with the very gestures that made it here.
public sealed class TypedEntries
{
    public const int Enter = 39, Escape = 40;
    private const int MaxEvents = 40;

    // One entry, it goes on growing until ENTER, also after its field was named.
    public sealed class Entry
    {
        internal readonly List<PointerEvent> Events = [];
        internal bool Done;
        internal int Mfd;
    }

    private readonly Lock _lock = new();
    private readonly Dictionary<string, Entry> _fields = new();
    private Entry? _current;

    // The entry being typed, or the one ENTER has just closed.
    public Entry? Current { get { lock (_lock) return _current; } }

    // One of this pilot's own gestures.
    public void Add(PointerEvent e)
    {
        if (!ReplayOrder.IsDisplay(e.Key)) return;
        lock (_lock)
        {
            if (!ReplayOrder.IsKey(e))
            {
                var mfd = e.Kind == PointerKind.Press ? Mfd(e) : 0;
                _current = mfd == 0 ? null : new() { Mfd = mfd };
                _current?.Events.Add(e);
                return;
            }
            if (_current is not { } entry) return;
            if (entry.Done || ReplayOrder.TypedOn(e) != entry.Mfd || e.HoldMs == Escape || entry.Events.Count >= MaxEvents)
            {
                _current = null;
                return;
            }
            entry.Events.Add(e);
            entry.Done = e.HoldMs == Enter;
        }
    }

    /// <summary>The value called <paramref name="field"/> came from this entry (null: not from typing).
    /// Emptied: another entry cleared the field, or a shorter text left this part of it empty.</summary>
    public void Made(string field, Entry? entry, bool emptied = false)
    {
        lock (_lock)
            if (emptied) { if (_fields.TryGetValue(field, out var by) && by != entry) _fields.Remove(field); }
            else if (entry is null) _fields.Remove(field);
            else _fields[field] = entry;
    }

    // The gestures that made the field, or none when they aren't known in full.
    public PointerEvent[] Again(string field)
    {
        lock (_lock)
            return _fields.TryGetValue(field, out var entry) && entry.Done && entry.Events.Count > 2
                ? entry.Events.Select((e, i) => i == 0 ? e with { GapMs = 0 } : e).ToArray() : [];
    }

    public void Clear() { lock (_lock) { _fields.Clear(); _current = null; } }

    private static int Mfd(PointerEvent e) =>
        e.Extra.StartsWith("m1:", StringComparison.Ordinal) ? 1 : e.Extra.StartsWith("m2:", StringComparison.Ordinal) ? 2 : 0;
}

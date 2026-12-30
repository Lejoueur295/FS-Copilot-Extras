namespace FsCopilot.Connection;

// The bridge answers a new watch with the value it has now, once. Answers given in one frame overwrite each other:
// of 30 values asked for at once 2 came back.
public sealed class WatchTurns
{
    // Time between two questions: a few frames.
    public static readonly TimeSpan Gap = TimeSpan.FromMilliseconds(35);
    // A watch is said again this often: a bridge that started over has forgotten it.
    public static readonly TimeSpan Again = TimeSpan.FromSeconds(1);

    private sealed class Watch(string name, string units)
    {
        public readonly string Name = name, Units = units;
        public DateTime Asked = DateTime.MinValue;
        public bool Answered;
    }

    private readonly List<Watch> _all = [];

    public void Add(string name, string units)
    {
        lock (_all) if (!_all.Any(w => Same(w, name))) _all.Add(new Watch(name, units));
    }

    // False when nothing is left to watch.
    public bool Remove(string name)
    {
        lock (_all) { _all.RemoveAll(w => Same(w, name)); return _all.Count > 0; }
    }

    public void Answered(string name)
    {
        lock (_all) if (_all.Find(w => Same(w, name)) is { } watch) watch.Answered = true;
    }

    // Whose turn it's, if any. Fresh: the bridge has to forget it first, or it stays silent.
    public (string Name, string Units, bool Fresh)? Next(DateTime now)
    {
        lock (_all)
        {
            var next = _all.Where(w => now - w.Asked >= Again).MinBy(w => (w.Answered, w.Asked));
            if (next is null) return null;
            next.Asked = now;
            return (next.Name, next.Units, !next.Answered);
        }
    }

    private static bool Same(Watch w, string name) => w.Name.Equals(name, StringComparison.OrdinalIgnoreCase);
}

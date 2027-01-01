namespace FsCopilot.Network;

using System.Linq;

/// <summary>
/// Who may take part. A pilot nobody here asked for waits until this pilot lets them in: until then nothing they
/// send is used and nothing is sent to them. Whoever this pilot joins, and whoever a pilot already in introduces,
/// needs no question. It goes by peer ID and lasts until Leave or the end of the app.
/// </summary>
public sealed class JoinGate(Func<DateTime>? clock = null)
{
    public enum Answer { Wait, Yes, No }

    public sealed record Request(string PeerId, string Name);

    private sealed class Waiting(DateTime since)
    {
        public readonly DateTime Since = since;
        public readonly HashSet<object> Links = new(ReferenceEqualityComparer.Instance);   // one pilot can come over several
        public string Name = string.Empty;
        public bool Shown, Expired;
    }

    internal static readonly TimeSpan Patience = TimeSpan.FromSeconds(60), RefusedFor = TimeSpan.FromSeconds(60), NameWait = TimeSpan.FromSeconds(2);
    private const int LongestName = 32;

    private readonly Func<DateTime> _clock = clock ?? (() => DateTime.UtcNow);
    private readonly Lock _lock = new();
    private readonly HashSet<string> _allowed = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTime> _refused = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Waiting> _waiting = new(StringComparer.Ordinal);
    private readonly BehaviorSubject<IReadOnlyList<Request>> _requests = new([]);
    private readonly Subject<Request> _accepted = new();

    /// <summary>Who is waiting for an answer, the first one first.</summary>
    public IObservable<IReadOnlyList<Request>> Requests => _requests;

    /// <summary>Someone was let in by this pilot: the others have to hear of them.</summary>
    public IObservable<Request> Accepted => _accepted;

    public bool Allows(string id) { lock (_lock) return _allowed.Contains(id); }

    /// <summary>Asked again and again for a link that waits: no answer in a minute is a no.</summary>
    public Answer Ask(string id, object link)
    {
        lock (_lock)
        {
            if (_allowed.Contains(id)) return Answer.Yes;
            var now = _clock();
            if (_refused.TryGetValue(id, out var at))
            {
                if (now - at < RefusedFor) return Answer.No;
                _refused.Remove(id);
            }
            if (!_waiting.TryGetValue(id, out var w)) _waiting[id] = w = new(now);
            w.Links.Add(link);
            if (!w.Expired && now - w.Since >= Patience) { w.Expired = true; Publish(); }
            if (w.Expired) return Answer.No;
            // The name arrives a moment after the link.
            if (!w.Shown && (w.Name.Length > 0 || now - w.Since >= NameWait)) { w.Shown = true; Publish(); }
            return Answer.Wait;
        }
    }

    public void Named(string id, string name)
    {
        lock (_lock)
        {
            if (!_waiting.TryGetValue(id, out var w) || w.Name.Length > 0) return;
            w.Name = new string(name.Where(c => !char.IsControl(c)).Take(LongestName).ToArray()).Trim();
            if (w.Shown) Publish();
        }
    }

    /// <summary>That link is gone. With the last one, the question goes too.</summary>
    public void Gone(string id, object link)
    {
        lock (_lock)
        {
            if (!_waiting.TryGetValue(id, out var w)) return;
            w.Links.Remove(link);
            if (w.Links.Count == 0 && _waiting.Remove(id)) Publish();
        }
    }

    /// <summary>No question: this pilot joins them, or a pilot already in introduced them.</summary>
    public void Allow(string id)
    {
        lock (_lock)
        {
            _refused.Remove(id);
            _allowed.Add(id);
            if (_waiting.Remove(id)) Publish();
        }
    }

    public void Accept(string id)
    {
        Request let;
        lock (_lock)
        {
            if (!_waiting.TryGetValue(id, out var w) || w.Expired) return;
            let = new(id, w.Name);
            _allowed.Add(id);
            _waiting.Remove(id);
            Publish();
        }
        _accepted.OnNext(let);
    }

    /// <summary>Not asked again for a minute.</summary>
    public void Refuse(string id)
    {
        lock (_lock)
        {
            if (!_waiting.Remove(id)) return;
            _refused[id] = _clock();
            Publish();
        }
    }

    /// <summary>The session is over: everyone is asked about again.</summary>
    public void Clear()
    {
        lock (_lock)
        {
            _allowed.Clear();
            _refused.Clear();
            _waiting.Clear();
            Publish();
        }
    }

    private void Publish() => _requests.OnNext(_waiting.Where(w => w.Value is { Shown: true, Expired: false })
        .OrderBy(w => w.Value.Since).Select(w => new Request(w.Key, w.Value.Name)).ToArray());
}

/// <summary>What someone waiting has sent so far, used once they are in: it says what they want on joining.</summary>
internal sealed class HeldPackets
{
    private const int MaxCount = 256, MaxBytes = 1 << 20;
    private readonly Lock _lock = new();
    private List<byte[]> _packets = [];
    private int _bytes;

    public void Add(byte[] data)
    {
        lock (_lock)
        {
            if (_packets.Count >= MaxCount || _bytes + data.Length > MaxBytes) return;
            _packets.Add(data);
            _bytes += data.Length;
        }
    }

    public List<byte[]> Take()
    {
        lock (_lock)
        {
            var all = _packets;
            _packets = [];
            _bytes = 0;
            return all;
        }
    }
}

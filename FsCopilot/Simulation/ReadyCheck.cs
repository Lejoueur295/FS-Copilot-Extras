namespace FsCopilot.Simulation;

using Network;

/// <summary>
/// "Ready for pushback?" One asks, everybody who works the aircraft answers, and all hear it when the last one is ready. Nothing in
/// the aircraft is held back by it. An observer isn't waited for.
/// </summary>
public sealed class ReadyCheck : IDisposable
{
    private readonly CompositeDisposable _d = new();
    private readonly INetwork _net;
    private readonly Crew _crew;
    private readonly string _self;
    private readonly Lock _gate = new();
    private readonly Crew.Agreed<string> _ask = new("");
    private readonly Dictionary<string, bool> _said = new();
    private readonly List<ReadySay> _early = [];
    private readonly HashSet<string> _known = [];
    private bool _all;

    public event Action? Changed;

    public ReadyCheck(INetwork net, Crew crew, MasterSwitch master) : this(net, crew, master.SelfId) { }
    internal ReadyCheck(INetwork net, Crew crew, string self)
    {
        _net = net; _crew = crew; _self = self;
        net.RegisterPacket<ReadyAsk, ReadyAsk.Codec>();
        net.RegisterPacket<ReadySay, ReadySay.Codec>();
        _d.Add(net.Stream<ReadyAsk>().Subscribe(p =>
        {
            if (_crew.RoleOf(p.By) == CrewPost.Observer || p.What.Length > 60) return;
            lock (_gate)
            {
                if (!_ask.Take(p.Turn, p.By, p.What)) return;
                _said.Clear(); _all = false;
                if (p.What.Length > 0) _said[p.By] = true;
                foreach (var e in _early.Where(e => e.Turn == p.Turn && e.By == p.By)) _said[e.From] = e.Yes;
                _early.Clear();
            }
            if (p.What.Length > 0) _crew.Announce($"{Name(p.By)} asks: ready for {p.What}?");
            Look();
        }));
        _d.Add(net.Stream<ReadySay>().Subscribe(p =>
        {
            lock (_gate)
            {
                if (p.Turn != _ask.Turn || p.By != _ask.By) { if (p.Turn >= _ask.Turn && _early.Count < 50) _early.Add(p); return; }
                if (_said.TryGetValue(p.From, out var had) && had == p.Yes) return;
                _said[p.From] = p.Yes;
            }
            if (!p.Yes) _crew.Announce($"{Name(p.From)} isn't ready.");
            Look();
        }));
        _d.Add(net.Peers.Subscribe(peers =>
        {
            ReadyAsk? ask = null; ReadySay? say = null;
            lock (_gate)
            {
                var now = peers.Where(p => p.Connected).Select(p => p.PeerId).ToHashSet();
                var fresh = !now.IsSubsetOf(_known);
                _known.Clear(); _known.UnionWith(now);
                foreach (var gone in _said.Keys.Where(k => k != _self && !now.Contains(k)).ToArray()) _said.Remove(gone);
                // A finished one is over: who comes later isn't asked.
                if (fresh && _ask.Value.Length > 0 && !_all)
                {
                    ask = new(_ask.Turn, _ask.By, _ask.Value);
                    if (_said.TryGetValue(_self, out var mine)) say = new(_ask.Turn, _ask.By, _self, mine);
                }
            }
            if (ask is not null) Send(ask);
            if (say is not null) Send(say);
            Look();
        }));
        _crew.Changed += Look;      // somebody is an observer now, or isn't any more
    }

    public void Dispose() { _crew.Changed -= Look; _d.Dispose(); }

    public bool MayAnswer => _crew.Role != CrewPost.Observer && !_net.IsPassenger;
    /// <summary>What for. Empty: nobody asked.</summary>
    public string What { get { lock (_gate) return _ask.Value; } }
    public bool? Mine { get { lock (_gate) return _said.TryGetValue(_self, out var yes) ? yes : null; } }
    public bool AllReady { get { lock (_gate) return _all; } }
    /// <summary>Everybody else who is asked, and what they said. Null: nothing yet.</summary>
    public IReadOnlyList<(string Name, bool? Ready)> Others
    {
        get
        {
            var others = _crew.Others.Where(o => o.Role != CrewPost.Observer).ToArray();
            lock (_gate) return others.Select(o => (o.Name, _said.TryGetValue(o.Id, out var yes) ? yes : (bool?)null)).ToArray();
        }
    }

    public void Ask(string what) => Set(what.Trim());
    public void Stop() => Set("");

    private void Set(string what)
    {
        if (!MayAnswer) return;
        ReadyAsk ask;
        lock (_gate)
        {
            _ask.Set(_self, what);
            _said.Clear(); _all = false;
            if (what.Length > 0) _said[_self] = true;
            ask = new(_ask.Turn, _self, what);
        }
        Send(ask);
        Look();
    }

    public void Answer(bool yes)
    {
        if (!MayAnswer) return;
        ReadySay say;
        lock (_gate)
        {
            if (_ask.Value.Length == 0) return;
            _said[_self] = yes;
            say = new(_ask.Turn, _ask.By, _self, yes);
        }
        Send(say);
        Look();
    }

    private void Look()
    {
        var all = Others.All(o => o.Ready == true) && (!MayAnswer || Mine == true);
        string? say = null;
        lock (_gate)
        {
            // Alone there is nobody to wait for, and nothing to say.
            if (_ask.Value.Length > 0 && all && !_all && _known.Count > 0) say = $"Everybody is ready for {_ask.Value}.";
            _all = _ask.Value.Length > 0 && all;
        }
        if (say is not null) _crew.Announce(say);
        Changed?.Invoke();
    }

    private string Name(string peer) => _crew.Others.FirstOrDefault(o => o.Id == peer).Name ?? peer;
    private void Send<T>(T packet) where T : notnull
    {
        try { _net.SendAll(packet); }
        catch (Exception e) { Log.Warning("[Ready] Not sent: {Message}", e.Message); }
    }
}

// What: "pushback". Empty: never mind.
public record ReadyAsk(int Turn, string By, string What) : INotForPassengers
{
    public class Codec : IPacketCodec<ReadyAsk>
    {
        public void Encode(ReadyAsk p, BinaryWriter bw) { bw.Write(p.Turn); bw.Write(p.By); bw.Write(p.What); }
        public ReadyAsk Decode(BinaryReader br) => new(br.ReadInt32(), br.ReadString(), br.ReadString());
    }
}

public record ReadySay(int Turn, string By, string From, bool Yes) : INotForPassengers
{
    public class Codec : IPacketCodec<ReadySay>
    {
        public void Encode(ReadySay p, BinaryWriter bw) { bw.Write(p.Turn); bw.Write(p.By); bw.Write(p.From); bw.Write(p.Yes); }
        public ReadySay Decode(BinaryReader br) => new(br.ReadInt32(), br.ReadString(), br.ReadString(), br.ReadBoolean());
    }
}

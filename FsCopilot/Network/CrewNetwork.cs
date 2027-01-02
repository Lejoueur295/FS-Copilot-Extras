namespace FsCopilot.Network;

// A passenger may send these. Everything else they send is dropped before it leaves the PC.
public interface IFromPassenger;

// What a PC does for the others besides flying: time, weather, traffic, ATC. A pilot who took a passenger seat goes on
// with it.
public interface IFromHost;

// Not delivered to a passenger: ATC audio, CPDLC, seat checks.
public interface INotForPassengers;

/// <summary>
/// Pilots and passengers, on top of any transport. Every PC says which one it is once a second; until a peer has
/// said so it's shown as still connecting, so nothing ever takes a passenger for a pilot.
/// With keys it's also the door: who is linked but wasn't let in isn't shown at all, and can't read or send anything.
/// </summary>
public sealed class CrewNetwork : INetwork, IDisposable
{
    // A peer that says nothing for this long is taken for a pilot.
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(3);

    private readonly INetwork _inner;
    private readonly string _self;
    private readonly CompositeDisposable _d = new();
    private readonly Subject<Unit> _changed = new();
    private readonly Subject<Unit> _refused = new();
    private readonly object _gate = new();
    private readonly Dictionary<string, bool> _roles = new(StringComparer.Ordinal);    // true: passenger
    private readonly Dictionary<string, bool> _left = new(StringComparer.Ordinal);     // PeerLeft can come after the peer is gone
    private readonly Dictionary<string, DateTime> _seen = new(StringComparer.Ordinal);
    private volatile bool _anyone;
    private volatile string? _joinedWith;
    private volatile string? _open;

    // ---- The door ----
    internal TimeSpan AskFor { get; init; } = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan GoneAfter = TimeSpan.FromSeconds(5);      // a joiner says hello every second
    private static readonly TimeSpan NotAgainFor = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan SilentFor = TimeSpan.FromSeconds(15);
    private const int MostAsking = 5;
    private sealed record Asking(JoinHello Hello, DateTime Since, DateTime Last);

    private readonly SessionKeys? _keys;
    private readonly string _name;
    private readonly Func<bool> _ask;
    private readonly Dictionary<string, (byte[] Key, bool Pilot, bool Accepted)> _letIn = new(StringComparer.Ordinal);
    private readonly HashSet<string> _dropped = new(StringComparer.Ordinal);       // their link ended, nothing heard since
    private readonly Dictionary<string, Asking> _asking = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (JoinState State, DateTime Until)> _answered = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTime> _heard = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _names = new(StringComparer.Ordinal);
    private readonly BehaviorSubject<IReadOnlyList<JoinRequest>> _requests = new([]);
    private readonly Subject<Unit> _waiting = new();
    private volatile string? _target;
    private volatile bool _in, _entered;
    private volatile bool _leads;        // each joined the other, and this PC's keys count
    private volatile string? _host;      // who decides who gets in. Null: this PC
    private volatile bool _hostAsks = true;
    private readonly BehaviorSubject<(bool Host, bool Asks)> _rule = new((true, false));
    private TaskCompletionSource<ConnectionResult>? _done;

    /// <summary>Pilots who want to join and wait for an answer, the first one first.</summary>
    public IObservable<IReadOnlyList<JoinRequest>> Requests => _requests;

    /// <summary>The pilot we join was asked: this can take a while.</summary>
    public IObservable<Unit> Waiting => _waiting;

    /// <summary>Whether this PC decides who can join as a pilot, and whether pilots are asked about. Only the host's setting counts.</summary>
    public IObservable<(bool Host, bool Asks)> Rule => _rule.DistinctUntilChanged();

    // The host left: whoever is still there decides for themselves.
    private string? HostAboard { get { lock (_gate) return _host is { } host && _roles.ContainsKey(host) ? host : null; } }
    private bool Asks => HostAboard is null ? _ask() : _hostAsks;

    /// <summary>We're about to be in: nothing of the session came through yet. On the network thread.</summary>
    public event Action? Entering;

    public INetwork Inner => _inner;
    public bool IsPassenger => IsGuest || _riding;

    /// <summary>On board with a passenger code: no way into the cockpit.</summary>
    public bool IsGuest => _joinedWith is not null;

    private volatile bool _riding;
    /// <summary>A pilot in a passenger seat, for as long as they like. Still has the pilots' keys.</summary>
    public bool Riding
    {
        get => _riding;
        set
        {
            if (_riding == value) return;
            _riding = value;
            Log.Information("[Crew] This pilot {What}", value ? "takes a passenger seat" : "is back in the cockpit");
            Say();
            _changed.OnNext(Unit.Default);
        }
    }
    public IObservable<ICollection<Peer>> Peers { get; }
    public IObservable<bool> Connecting => _inner.Connecting;
    public IObservable<string> PeerLeft => _keys is null ? _inner.PeerLeft : _inner.PeerLeft.Where(WasOnBoard);
    public IObservable<bool> IdTaken => _inner.IdTaken;

    /// <summary>The pilot whose code we joined with has closed it, or made another one.</summary>
    public IObservable<Unit> Refused => _refused;

    /// <summary>The code passengers can join with now. Null: none can, and those on board are sent off.</summary>
    public string? OpenCode { get => _open; set => _open = value; }

    /// <param name="keys">The same ones the transport seals with. Null: no door, everyone linked is on board.</param>
    /// <param name="ask">Pilots are asked about before they get in.</param>
    public CrewNetwork(INetwork inner, string self, SessionKeys? keys = null, string name = "", Func<bool>? ask = null)
    {
        _inner = inner;
        _self = self;
        _keys = keys;
        _name = name;
        _ask = ask ?? (() => false);
        inner.RegisterPacket<CrewRole, CrewRole.Codec>();
        inner.RegisterPacket<PassengerRefused, PassengerRefused.Codec>();
        inner.RegisterPacket<JoinHello, JoinHello.Codec>();
        inner.RegisterPacket<JoinGrant, JoinGrant.Codec>();
        inner.RegisterPacket<JoinAnswer, JoinAnswer.Codec>();
        if (inner is DirectNetwork direct && keys is not null) direct.OnBoard = id => { lock (_gate) return _roles.ContainsKey(id); };

        Peers = inner.Peers
            .CombineLatest(_changed.StartWith(Unit.Default), (peers, _) => Mark(peers))
            .Publish()
            .RefCount();

        _d.Add(inner.Peers
            .Select(p => string.Join(' ', p.Where(x => x.Connected).Select(x => x.PeerId).Order(StringComparer.Ordinal)))
            .DistinctUntilChanged()
            .Subscribe(ids => { _anyone = ids.Length > 0; Say(); }));
        _d.Add(Observable.Interval(TimeSpan.FromSeconds(1)).Subscribe(_ =>
        {
            Say();
            if (_keys is not null) { Door(); return; }
            bool waiting;
            lock (_gate) waiting = _seen.Keys.Any(id => !_roles.ContainsKey(id));
            if (waiting) _changed.OnNext(Unit.Default);
        }));

        _d.Add(inner.Stream<CrewRole>().Subscribe(OnRole));
        _d.Add(inner.Stream<PassengerRefused>()
            .Where(r => r.Peer == _self && r.Code == _joinedWith)
            .Subscribe(_ => _refused.OnNext(Unit.Default)));

        if (keys is null) return;
        keys.Entering += Enter;
        keys.Taken += OnTaken;
        _d.Add(inner.Stream<JoinHello>().Subscribe(OnHello));
        _d.Add(inner.Stream<JoinAnswer>().Subscribe(OnAnswer));
        _d.Add(inner.PeerLeft.Subscribe(id => { lock (_gate) _dropped.Add(id); }));
    }

    private void Say()
    {
        var (host, asks) = (HostAboard, Asks);
        _rule.OnNext((host is null, asks));
        if (_anyone) _inner.SendAll(new CrewRole(_self, _joinedWith ?? (_riding ? "-" : ""), host ?? _self, asks));
    }

    private void OnRole(CrewRole r)
    {
        if (r.Peer == _self) return;
        var passenger = r.ByPassenger || r.Code.Length > 0;
        var host = r.Peer == _target && !_in;
        if (host) Enter();   // first: once it has a role it shows as connected
        bool news;
        lock (_gate)
        {
            // A passenger saying they're one of the pilots.
            if (r.ByPassenger && _roles.TryGetValue(r.Peer, out var known) && !known) return;
            _heard[r.Peer] = DateTime.UtcNow;
            _dropped.Remove(r.Peer);
            news = !_roles.TryGetValue(r.Peer, out var was) || was != passenger;
            _roles[r.Peer] = passenger;
        }
        if (host) _host = _leads ? null : r.Peer;
        if (r.Peer == _host && !r.ByPassenger)
        {
            _hostAsks = r.Asks;
            // Joined through a pilot who isn't the host: the host is who they say. Each takes the other for it: the first ID is.
            if (r.Host != _self) _host = r.Host;
            else if (string.CompareOrdinal(_self, r.Peer) < 0) _host = null;
        }
        if (news)
        {
            Log.Information("[Crew] {Peer} is a {Role}", r.Peer, passenger ? "passenger" : "pilot");
            if (_keys is not null)
            {
                _inner.ResetPacketLoss();   // what got lost while they waited says nothing
                Introduce();
            }
            _changed.OnNext(Unit.Default);
        }
        if (host)
        {
            _in = true;
            Done(ConnectionResult.Success);
        }
        if (passenger && r.Code != _open && PassengerCode.Target(r.Code) == _self)
            _inner.SendAll(new PassengerRefused(r.Peer, r.Code));
    }

    // ---- Letting in ----

    private void OnHello(JoinHello h)
    {
        if (h.To != _self || h.Peer == _self || h.Peer.Length is 0 or > 64) return;
        if (h.Code.Length > 0)
        {
            if (h.Code == _open && !IsGuest) LetIn(h, pilot: false);
            else Answer(h.Peer, JoinState.Refused);
            return;
        }
        if (IsGuest) { Answer(h.Peer, JoinState.Refused); return; }

        // Each joins the other: no need to ask. The first ID in order is the one whose keys count.
        if (h.Peer == _target && !_in)
        {
            if (string.CompareOrdinal(_self, h.Peer) > 0) return;
            _leads = true;
            Enter();
            LetIn(h, pilot: true, accepted: true);
            return;
        }

        var (now, asks, isHost) = (DateTime.UtcNow, Asks, HostAboard is null);
        JoinState state;
        lock (_gate)
        {
            // Dropped and back isn't asked again. Somebody who came in while anyone could is, once they've left.
            if (!asks || _letIn.TryGetValue(h.Peer, out var before) && before.Pilot && before.Key.AsSpan().SequenceEqual(h.Key)
                && (before.Accepted || _roles.ContainsKey(h.Peer) && !_dropped.Contains(h.Peer)))
                state = (JoinState)255;
            else if (!isHost) state = JoinState.NotHost;
            else if (_answered.TryGetValue(h.Peer, out var said) && said.Until > now) state = said.State;
            else if (_asking.TryGetValue(h.Peer, out var asking))
            {
                // Somebody else with the same ID: the one who asked first is the one the question is about.
                if (!asking.Hello.Key.AsSpan().SequenceEqual(h.Key)) return;
                _asking[h.Peer] = asking with { Last = now };
                state = JoinState.Waiting;
            }
            else if (_asking.Count >= MostAsking) state = JoinState.Refused;
            else
            {
                _asking[h.Peer] = new(h, now, now);
                Log.Information("[Crew] {Peer} ({Name}) asks to join", h.Peer, Clean(h.Name));
                state = JoinState.Waiting;
            }
        }
        if (state == (JoinState)255) LetIn(h, pilot: true);
        else Answer(h.Peer, state);
        ShowRequests();
    }

    /// <summary>The answer to one of <see cref="Requests"/>.</summary>
    public void Answer(string peer, bool yes)
    {
        Asking? asking;
        lock (_gate)
        {
            if (!_asking.Remove(peer, out asking)) return;
            if (!yes) _answered[peer] = (JoinState.Refused, DateTime.UtcNow + NotAgainFor);
        }
        Log.Information("[Crew] {Peer} was {Answer}", peer, yes ? "let in" : "refused");
        if (yes) LetIn(asking.Hello, pilot: true, accepted: true);
        else Answer(peer, JoinState.Refused);
        ShowRequests();
    }

    private void Answer(string peer, JoinState state) => _inner.SendAll(new JoinAnswer(_self, peer, state));

    private void LetIn(JoinHello h, bool pilot, bool accepted = false)
    {
        if (_keys!.Grant(h.Peer, h.Key, pilot) is not { } grant) return;
        lock (_gate)
        {
            accepted |= _letIn.TryGetValue(h.Peer, out var was) && was.Accepted && was.Key.AsSpan().SequenceEqual(h.Key);
            _letIn[h.Peer] = (h.Key, pilot, accepted);
            _names[h.Peer] = Clean(h.Name);
            // The host went and now joins us.
            if (h.Peer == _host && (!_roles.ContainsKey(h.Peer) || _dropped.Contains(h.Peer))) _host = null;
            _asking.Remove(h.Peer);
            _answered.Remove(h.Peer);
        }
        _inner.SendAll(grant);
        Say();
    }

    // Who is on board, for everyone on board: they link to each other.
    private void Introduce()
    {
        PeerTags tags;
        lock (_gate)
            tags = new([new(_self, _name), .. _roles.Keys.Select(id => new PeerTags.Tag(id, _names.GetValueOrDefault(id, "")))]);
        _inner.SendAll(tags);
        (_inner as DirectNetwork)?.Gossip();
    }

    private void ShowRequests()
    {
        lock (_gate)
        {
            var now = _asking.Values.OrderBy(a => a.Since).Select(a => new JoinRequest(a.Hello.Peer, Clean(a.Hello.Name))).ToArray();
            if (!now.SequenceEqual(_requests.Value)) _requests.OnNext(now);
        }
    }

    internal static string Clean(string name)
    {
        var text = string.Concat(name.Where(c => !char.IsControl(c) && char.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.Format)).Trim();
        return text.Length > 24 ? text[..24] + "…" : text;
    }

    // Once a second.
    private void Door()
    {
        var now = DateTime.UtcNow;
        List<string> late = [], silent = [];
        var hello = false;
        lock (_gate)
        {
            if (HostAboard is not null) _asking.Clear();   // joined somebody meanwhile: no longer ours to answer, the next hello says so
            foreach (var (id, a) in _asking.ToArray())
            {
                if (now - a.Since > AskFor) { late.Add(id); _answered[id] = (JoinState.NoAnswer, now + GoneAfter); }
                else if (now - a.Last <= GoneAfter) continue;
                _asking.Remove(id);
            }
            foreach (var id in _roles.Keys)
                if (now - _heard.GetValueOrDefault(id) > SilentFor) silent.Add(id);
            foreach (var id in silent) { _roles.Remove(id, out var was); _left[id] = was; }
            if (_target is { } target)
            {
                // In, but the host has gone quiet: it may have other keys by now.
                var quiet = now - _heard.GetValueOrDefault(target);
                hello = !_in || !_leads && quiet > TimeSpan.FromSeconds(4) && quiet < TimeSpan.FromSeconds(30);
            }
        }
        foreach (var id in late) Answer(id, JoinState.NoAnswer);
        if (hello) SayHello();
        if (silent.Count > 0) _changed.OnNext(Unit.Default);
        ShowRequests();
    }

    // ---- Getting in ----

    private void SayHello()
    {
        if (_target is { } target) _inner.SendAll(new JoinHello(_self, _name, target, _joinedWith ?? "", _keys!.PublicKey));
    }

    private void OnAnswer(JoinAnswer a)
    {
        if (a.To != _self || a.From != _target || _in) return;
        switch (a.State)
        {
            case JoinState.Waiting: _waiting.OnNext(Unit.Default); break;
            case JoinState.NoAnswer: Done(ConnectionResult.NoAnswer); break;
            case JoinState.NotHost: Done(ConnectionResult.NotHost); break;
            default: Done(ConnectionResult.Refused); break;
        }
    }

    private void Done(ConnectionResult result) => _done?.TrySetResult(result);

    private void Enter()
    {
        lock (_gate)
        {
            if (_entered || _target is null) return;
            _entered = true;
        }
        Entering?.Invoke();
    }

    // The host's keys replaced ours. Whoever joined us before comes along.
    private void OnTaken()
    {
        List<JoinGrant> grants = [];
        lock (_gate)
        {
            _roles.Clear();
            _heard.Clear();
            foreach (var (id, (key, pilot, _)) in _letIn)
                if (id != _target && _keys!.Grant(id, key, pilot) is { } grant) grants.Add(grant);
        }
        foreach (var grant in grants) _inner.SendAll(grant);
        Say();
    }

    private async Task<ConnectionResult> Join(string address, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_roles.Count == 0) _keys!.Renew();   // so what the host sends is never read before we're in
            _in = _entered = _leads = false;
        }
        _target = null;
        _keys!.Expect(null);
        var done = _done = new(TaskCreationOptions.RunContinuationsAsynchronously);

        var result = await _inner.Connect(address, ct);
        if (result != ConnectionResult.Success) return result;
        var id = _inner is DirectNetwork direct ? await direct.IdAt(address, ct) : address;
        if (id is null) result = ConnectionResult.Failed;
        else
        {
            _keys.Expect(id);
            _target = id;
            bool already;
            lock (_gate) already = _roles.ContainsKey(id);
            if (already)
            {
                Enter();
                _in = true;
                Say();
                return ConnectionResult.Success;
            }
            SayHello();
            await using var stop = ct.Register(() => done.TrySetResult(ConnectionResult.Failed));
            result = await done.Task;
            if (result == ConnectionResult.Success) { Say(); return result; }
        }

        _target = null;
        _keys.Expect(null);
        bool alone;
        lock (_gate) alone = _roles.Count == 0;
        if (alone) _inner.Disconnect();   // the link alone is no use, and there is nobody else to lose
        return result;
    }

    private bool WasOnBoard(string id)
    {
        lock (_gate) return _roles.ContainsKey(id) || _left.ContainsKey(id);
    }

    private ICollection<Peer> Mark(ICollection<Peer> peers)
    {
        var now = DateTime.UtcNow;
        lock (_gate)
        {
            foreach (var gone in _roles.Keys.Union(_seen.Keys).Except(peers.Select(p => p.PeerId)).ToArray())
            {
                if (_roles.Remove(gone, out var was)) _left[gone] = was;
                _seen.Remove(gone);
            }
            foreach (var p in peers)
                if (p.Name.Length > 0) _names[p.PeerId] = p.Name;
            if (_keys is not null)
                return peers.Where(p => _roles.ContainsKey(p.PeerId))
                    .Select(p => p with { Passenger = _roles[p.PeerId], Name = p.Name.Length > 0 ? p.Name : _names.GetValueOrDefault(p.PeerId, "") }).ToArray();
            return peers.Select(p =>
            {
                if (_roles.TryGetValue(p.PeerId, out var passenger)) return p with { Passenger = passenger };
                if (!p.Connected) return p;
                if (!_seen.TryGetValue(p.PeerId, out var since)) _seen[p.PeerId] = since = now;
                return now - since < Grace ? p with { Connected = false } : p;
            }).ToArray();
        }
    }

    public bool IsPassengerPeer(string peerId)
    {
        lock (_gate) return _roles.TryGetValue(peerId, out var is1) ? is1 : _left.GetValueOrDefault(peerId);
    }

    /// <param name="target">A pilot's code or address, or a passenger code.</param>
    public async Task<ConnectionResult> Connect(string target, CancellationToken ct)
    {
        var pilot = _inner is DirectNetwork ? null : PassengerCode.Target(target);   // there it's an address
        _joinedWith = pilot is null ? null : target;
        var result = _keys is null ? await _inner.Connect(pilot ?? target, ct) : await Join(pilot ?? target, ct);
        if (result != ConnectionResult.Success) _joinedWith = null;
        else Say();
        return result;
    }

    public void Disconnect()
    {
        _joinedWith = null;
        Riding = false;
        _inner.Disconnect();
        if (_keys is null) return;
        _target = _host = null;
        _leads = false;
        _keys.Expect(null);
        _keys.Renew();
        lock (_gate)
        {
            _letIn.Clear(); _asking.Clear(); _answered.Clear(); _dropped.Clear();
            // Now, not with the next list of peers: joining again within that second would think we're still in.
            foreach (var (id, was) in _roles) _left[id] = was;
            _roles.Clear();
        }
        ShowRequests();
        Done(ConnectionResult.Failed);
    }

    public void DrainDisconnect(TimeSpan grace) => _inner.DrainDisconnect(grace);

    public void SendAll<TPacket>(TPacket packet, bool unreliable = false) where TPacket : notnull
    {
        if (MaySend<TPacket>()) _inner.SendAll(packet, unreliable);
    }

    public void SendAll<TPacket>(TPacket packet, Delivery delivery) where TPacket : notnull
    {
        if (MaySend<TPacket>()) _inner.SendAll(packet, delivery);
    }

    private bool MaySend<TPacket>() => !IsPassenger || typeof(IFromPassenger).IsAssignableFrom(typeof(TPacket)) ||
        !IsGuest && typeof(IFromHost).IsAssignableFrom(typeof(TPacket));

    public void RegisterPacket<TPacket, TCodec>() where TPacket : notnull where TCodec : IPacketCodec<TPacket>, new() =>
        _inner.RegisterPacket<TPacket, TCodec>();

    public IObservable<TPacket> Stream<TPacket>() => typeof(INotForPassengers).IsAssignableFrom(typeof(TPacket))
        ? _inner.Stream<TPacket>().Where(_ => !IsGuest)
        : _inner.Stream<TPacket>();

    public IObservable<TPacket> Stream<TPacket>(Func<TPacket, bool> mine) => typeof(INotForPassengers).IsAssignableFrom(typeof(TPacket))
        ? _inner.Stream(mine).Where(_ => !IsGuest)
        : _inner.Stream(mine);

    public void ResetPacketLoss() => _inner.ResetPacketLoss();

    public void Dispose()
    {
        _d.Dispose();
        (_inner as IDisposable)?.Dispose();
        _keys?.Dispose();
    }
}

/// <summary>A pilot who wants to join.</summary>
public sealed record JoinRequest(string Peer, string Name);

// Code: the one a passenger joined with, "-" for a pilot in a passenger seat, empty for a pilot.
// Host: who decides who gets in. Asks: pilots are asked about first, the host's setting.
public record CrewRole(string Peer, string Code, string Host = "", bool Asks = false) : IFromPassenger, IMarked
{
    public bool ByPassenger { get; set; }

    public class Codec : IPacketCodec<CrewRole>
    {
        public void Encode(CrewRole p, BinaryWriter bw) { bw.Write(p.Peer); bw.Write(p.Code); bw.Write(p.Host); bw.Write(p.Asks); }
        public CrewRole Decode(BinaryReader br) => new(br.ReadString(), br.ReadString(), br.ReadString(), br.ReadBoolean());
    }
}

public record PassengerRefused(string Peer, string Code)
{
    public class Codec : IPacketCodec<PassengerRefused>
    {
        public void Encode(PassengerRefused p, BinaryWriter bw) { bw.Write(p.Peer); bw.Write(p.Code); }
        public PassengerRefused Decode(BinaryReader br) => new(br.ReadString(), br.ReadString());
    }
}

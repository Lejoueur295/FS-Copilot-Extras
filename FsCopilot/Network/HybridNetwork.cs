namespace FsCopilot.Network;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;

public sealed class HybridNetwork : INetwork, IDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private CancellationTokenSource _session = new();      // ends with Disconnect
    private readonly Lock _introduce = new();
    private HashSet<(string, Peer.TransportKind)> _linked = [];
    private readonly string _peerId;
    private readonly string _name;
    private static readonly TimeSpan DirectAttemptTimeout = TimeSpan.FromSeconds(4);

    private readonly P2PNetwork _p2p;
    private readonly RelayNetwork _relay;
    private readonly bool _direct;
    private int _connecting;
    private readonly BehaviorSubject<int> _connectingCount = new(0);

    public IObservable<ICollection<Peer>> Peers { get; }

    public IObservable<bool> Connecting => _connectingCount.Select(n => n > 0).DistinctUntilChanged();

    public IObservable<string> PeerLeft => Observable.Merge(_p2p.PeerLeft, _relay.PeerLeft);

    public IObservable<bool> IdTaken => _relay.IdTaken;

    /// <param name="direct">
    /// False skips the direct attempt and links through the relay only. A development switch:
    /// two instances on one machine always punch through to each other, so without it the relay
    /// path is never exercised. Both instances need it - a direct link forms as soon as either
    /// side asks the STUN server for an introduction.
    /// </param>
    public HybridNetwork(string host, string peerId, string name, bool direct = true)
    {
        _peerId = peerId;
        _name = name;
        _direct = direct;
        _p2p = new(host, peerId, name, false);
        _relay = new(host, peerId, name, false);
        if (!direct) Log.Warning("[Hybrid] Direct links disabled; every peer goes through the relay at {Host}", host);

        // Merge peers from both networks. Prefer connected, then Direct, if both exist
        // for the same PeerId.
        Peers = Observable.CombineLatest(
                _p2p.Peers.StartWith(),
                _relay.Peers.StartWith(),
                MergePeers)
            .Publish()
            .RefCount();
        
        Stream<PeerTags>().Subscribe(OnPeerTags, _cts.Token);
        Peers.Subscribe(Introduce, _cts.Token);
    }

    public void Dispose()
    {
        // Cancel first: a connect burst still running holds a token linked to this one.
        _cts.Cancel();
        _cts.Dispose();
        _p2p.Dispose();
        _relay.Dispose();
    }

    public async Task<ConnectionResult> Connect(string target, CancellationToken ct)
    {
        _connectingCount.OnNext(Interlocked.Increment(ref _connecting));
        try
        {
            if (_direct)
            {
                // 1) Try Direct with timeout = 5s (implemented here, not inside P2PNetwork)
                using var directCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                directCts.CancelAfter(DirectAttemptTimeout);

                var directResult = await _p2p.Connect(target, directCts.Token).ConfigureAwait(false);
                if (directResult == ConnectionResult.Success)
                    return ConnectionResult.Success;

                // If caller cancelled - stop here
                if (ct.IsCancellationRequested)
                    return ConnectionResult.Failed;
            }

            // 2) Fallback to Relay (use original token, no hidden timeout)
            return await _relay.Connect(target, ct).ConfigureAwait(false);
        }
        finally
        {
            _connectingCount.OnNext(Interlocked.Decrement(ref _connecting));
        }
    }

    public void Disconnect()
    {
        // The pilots still being connected to after a list of names: a relay link made after leaving brought this one back.
        Interlocked.Exchange(ref _session, new()).Cancel();
        // "Virtual disconnect" semantics depend on your implementations.
        // Here we call both to keep state consistent.
        _p2p.Disconnect();
        _relay.Disconnect();
    }

    public void DrainDisconnect(TimeSpan grace)
    {
        _p2p.DrainDisconnect(grace);
        _relay.DrainDisconnect(grace);
    }

    public void SendAll<TPacket>(TPacket packet, bool unreliable = false) where TPacket : notnull =>
        SendAll(packet, unreliable ? Delivery.Sequenced : Delivery.Reliable);

    public void SendAll<TPacket>(TPacket packet, Delivery delivery) where TPacket : notnull
    {
        // A direct link can still come up after the relay was taken as the way out: a pilot reached directly must
        // not get everything a second time. The relay passes a message on to everyone connected to it.
        _p2p.SendAll(packet, delivery);
        if (_relay.HasOther(_p2p.Reached())) _relay.SendAll(packet, delivery);
    }

    public void RegisterPacket<TPacket, TCodec>()
        where TPacket : notnull
        where TCodec : IPacketCodec<TPacket>, new()
    {
        // Register in both so decoding works no matter which transport delivered the packet.
        _p2p.RegisterPacket<TPacket, TCodec>();
        _relay.RegisterPacket<TPacket, TCodec>();
    }

    public IObservable<TPacket> Stream<TPacket>()
        => Observable.Merge(_p2p.Stream<TPacket>(), _relay.Stream<TPacket>());

    public void ResetPacketLoss()
    {
        _p2p.ResetPacketLoss();
        _relay.ResetPacketLoss();
    }

    private static ICollection<Peer> MergePeers(ICollection<Peer> p2pPeers, ICollection<Peer> relayPeers)
    {
        var dict = new Dictionary<string, Peer>(StringComparer.Ordinal);

        foreach (var p in p2pPeers) dict[p.PeerId] = p;
        foreach (var p in relayPeers)
        {
            if (!dict.TryGetValue(p.PeerId, out var direct) || (p.Connected && !direct.Connected))
                dict[p.PeerId] = p;
        }

        return dict.Values.ToArray();
    }

    // Each transport tells its own pilots about its own pilots. With one linked directly and one through the relay, those two
    // never heard of each other: when one is new or changes route (the relay first, then directly), everybody gets the whole list.
    private void Introduce(ICollection<Peer> peers)
    {
        var now = peers.Where(p => p.Connected).ToArray();
        lock (_introduce)
        {
            var news = now.Any(p => !_linked.Contains((p.PeerId, p.Transport)));
            _linked = now.Select(p => (p.PeerId, p.Transport)).ToHashSet();
            if (!news || !Mixed(now)) return;
        }
        SendAll(new PeerTags([new(_peerId, _name), .. now.Select(p => new PeerTags.Tag(p.PeerId, p.Name))]), Delivery.Reliable);
    }

    // Only then does a transport leave somebody out.
    internal static bool Mixed(IReadOnlyCollection<Peer> peers) => peers.Select(p => p.Transport).Distinct().Count() > 1;

    private void OnPeerTags(PeerTags tags)
    {
        var peerIds = tags.Peers
            .Select(t => t.PeerId)
            .Where(id => id != _peerId)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        _ = ConnectBurstAsync(peerIds);
    }

    private async Task ConnectBurstAsync(string[] peerIds)
    {
        using var hybridCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, _session.Token);
        hybridCts.CancelAfter(DirectAttemptTimeout * 2);

        try
        {
            var token = hybridCts.Token;
            var tasks = peerIds.Select(id => Connect(id, token)).ToArray();
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { /* normal */ }
        catch (Exception e) { Log.Error(e, "[Hybrid] ConnectBurst failed"); }
    }
}
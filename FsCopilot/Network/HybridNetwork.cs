namespace FsCopilot.Network;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;

public sealed class HybridNetwork : INetwork, IDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private CancellationTokenSource _session = new();      // ends with Disconnect
    private readonly string _peerId;
    private static readonly TimeSpan DirectAttemptTimeout = TimeSpan.FromSeconds(4);

    private readonly P2PNetwork _p2p;
    private readonly RelayNetwork _relay;
    private readonly bool _direct;
    private readonly Inbox _inbox;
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
    public HybridNetwork(string host, string peerId, string name, bool direct = true, SessionKeys? keys = null) :
        this(host, peerId, name, direct, false, keys) { }

    internal HybridNetwork(string host, string peerId, string name, bool direct, bool localOnly, SessionKeys? keys)
    {
        _inbox = new(keys);
        _peerId = peerId;
        _direct = direct;
        _p2p = new(host, peerId, name, false, localOnly, keys, _inbox);
        _relay = new(host, peerId, name, false, _inbox);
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
        // The relay passes a message on to everyone connected to it, also to those reached directly. Both ways get the
        // same sealed message, with one number: whoever gets it twice takes the first. Sealed twice, a press counted twice.
        var message = _inbox.Codecs.Encode(packet);
        _p2p.Send(message, delivery);
        if (_relay.HasOther(_p2p.Reached())) _relay.Send(message, delivery);
    }

    public void RegisterPacket<TPacket, TCodec>()
        where TPacket : notnull
        where TCodec : IPacketCodec<TPacket>, new()
    {
        _inbox.Codecs.Add<TPacket, TCodec>();   // the one both ways use
    }

    public IObservable<TPacket> Stream<TPacket>() => _inbox.Stream<TPacket>();

    public IObservable<TPacket> Stream<TPacket>(Func<TPacket, bool> mine) => _inbox.Stream(mine);

    internal P2PNetwork Direct => _p2p;
    internal RelayNetwork Relayed => _relay;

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

    private void OnPeerTags(PeerTags tags)
    {
        var peerIds = tags.Peers
            .Select(t => t.PeerId)
            .Where(id => id != _peerId)
            .Distinct(StringComparer.Ordinal)
            .Where(WorthATry)
            .ToArray();
        if (peerIds.Length == 0) return;

        _ = ConnectBurstAsync(peerIds);
    }

    // Who is on board is said at every change: one linked already gets another chance for a direct link now and then.
    private static readonly TimeSpan TryAgain = TimeSpan.FromSeconds(20);
    private readonly ConcurrentDictionary<string, DateTime> _tried = new(StringComparer.Ordinal);

    private bool WorthATry(string id)
    {
        var now = DateTime.UtcNow;
        if ((_relay.IsLinked(id) || _p2p.Reached().Contains(id)) && _tried.TryGetValue(id, out var last) && now - last < TryAgain) return false;
        _tried[id] = now;
        return true;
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
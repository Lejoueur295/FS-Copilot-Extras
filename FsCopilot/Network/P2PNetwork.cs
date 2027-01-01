namespace FsCopilot.Network;

using System.Buffers.Binary;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using LiteNetLib;
using LiteNetLib.Utils;
using Open.Nat;

public sealed class P2PNetwork : INetwork, IDisposable
{
    private const int StunPort = 3480;

    private static readonly TimeSpan IntroduceInterval = TimeSpan.FromSeconds(20);

    private static readonly byte[] LeftPayload = "left"u8.ToArray();
    
    private readonly CancellationTokenSource _cts = new();
    private readonly EventBasedNatPunchListener _natListener = new();
    private readonly EventBasedNetListener _netListener = new();
    private readonly ConcurrentDictionary<Type, object> _streams = new();
    private readonly Subject<Unit> _publish = new();
    private readonly Codecs _codecs = new Codecs()
            .Add<PeerTags, PeerTags.Codec>();
    
    private readonly ConcurrentDictionary<string, string> _peerNames = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<ConnectionResult>> _connectWaiters = new(StringComparer.Ordinal);
    
    // Sliding-window packet loss tracking (local EMA, no wire change)
    private readonly ConcurrentDictionary<string, PacketLossTracker> _lossTrackers = new(StringComparer.Ordinal);
    
    private readonly string _host;
    private readonly string _peerId;
    private readonly string _selfName;
    private readonly bool _autoConnect;
    private readonly NetManager _net;

    private IPEndPoint? _stunEndpoint;
    private int _connecting;
    private readonly BehaviorSubject<int> _connectingCount = new(0);
    private readonly Subject<string> _peerLeft = new();

    public IObservable<ICollection<Peer>> Peers { get; }

    public IObservable<bool> Connecting => _connectingCount.Select(n => n > 0).DistinctUntilChanged();

    public IObservable<string> PeerLeft => _peerLeft;

    // Null: everyone is let in.
    private readonly JoinGate? _joins;
    private readonly ConcurrentDictionary<NetPeer, HeldPackets> _held = new(ReferenceEqualityComparer.Instance);

    public P2PNetwork(string host, string peerId, string name, bool autoConnect = true, JoinGate? joins = null) : this(host, peerId, name, autoConnect, false, joins) { }

    internal P2PNetwork(string host, string peerId, string name, bool autoConnect, bool localOnly, JoinGate? joins = null)
    {
        _joins = joins;
        _host = host;
        _peerId = peerId;
        _selfName = name;
        _autoConnect = autoConnect;

        _net = new(_netListener)
        {
            NatPunchEnabled = true,
            UnconnectedMessagesEnabled = true,
            DisconnectTimeout = 15000,
            PingInterval = 500,
            ChannelsCount = Transport.ChannelsCount
        };
        _net.NatPunchModule.Init(_natListener);

        _natListener.NatIntroductionSuccess += OnNatIntroduction;
        _netListener.ConnectionRequestEvent += OnConnectionRequest;
        _netListener.PeerConnectedEvent += OnConnectionSuccess;
        _netListener.PeerDisconnectedEvent += OnPeerDisconnected;
        _netListener.NetworkReceiveEvent += OnMessage;
        _netListener.DeliveryEvent += OnDelivered;
        _netListener.NetworkReceiveUnconnectedEvent += OnUnconnected;

        var peers = new List<NetPeer>();
        Peers = Observable.Interval(TimeSpan.FromSeconds(1))
            .ObserveOn(TaskPoolScheduler.Default)
            .Select(_ =>
            {
                _net.GetPeersNonAlloc(peers,
                    ConnectionState.Connected | ConnectionState.Outgoing | ConnectionState.EndPointChange);
                return peers
                    .Where(p => p.Tag is string && IsIn(p))
                    .GroupBy(p => (string)p.Tag)
                    .Select(Shown)
                    .Select(p =>
                    {
                        var peerId = (string)p.Tag;
                        var tracker = _lossTrackers.GetOrAdd(peerId, _ => new PacketLossTracker());
                        var loss = tracker.RecordPercent(p.Statistics.PacketLossPercent);
                        
                        return new Peer(
                            peerId,
                            _peerNames.TryGetValue(peerId, out var peerName) ? peerName : string.Empty,
                            p.Ping,
                            loss,
                            Peer.TransportKind.Direct,
                            Connected: p.ConnectionState != ConnectionState.Outgoing);
                    })
                    .ToArray();
            })
            .Publish()
            .RefCount();
        
        Stream<PeerTags>().Subscribe(OnPeerTags, _cts.Token);
        if (autoConnect)
            _joins?.Accepted.ObserveOn(TaskPoolScheduler.Default)
                .Subscribe(r => SendAll(new PeerTags([new(_peerId, _selfName), new(r.PeerId, r.Name)])), _cts.Token);

        if (localOnly) _net.Start(IPAddress.Loopback, IPAddress.IPv6Loopback, 0);
        else Task.Run(() => Start(_cts.Token), _cts.Token);
        Task.Run(() => Loop(_cts.Token), _cts.Token);
        if (!localOnly) Task.Run(() => IntroduceLoop(_cts.Token), _cts.Token);
    }

    public void ResetPacketLoss()
    {
        foreach (var t in _lossTrackers.Values)
            t.Reset();
    }

    public void Dispose()
    {
        _cts.Cancel();
        _net.Stop();
        _publish.OnCompleted();

        foreach (var subj in _streams.Values)
        {
            var mi = subj.GetType().GetMethod("OnCompleted");
            mi?.Invoke(subj, null);
        }
    }

    private async Task Start(CancellationToken ct)
    {
        var portMapper = PortMapper.Upnp;
        var device = await GetNat(portMapper, ct);
        if (device == null)
        {
            portMapper = PortMapper.Pmp;
            device = await GetNat(portMapper, ct);
        }
        
        if (device != null)
        {
            try
            {
                _net.Start(device.LocalAddress, IPAddress.IPv6Any, 0);
                Log.Information("[Peer2Peer] BIND {Address}", device.LocalAddress);
            }
            catch (Exception)
            {
                _net.Start();
            }
        }
        else
        {
            _net.Start();
            return;
        }

        try
        {
            await device.CreatePortMapAsync(new(Protocol.Udp, _net.LocalPort, _net.LocalPort, "FS Copilot"));
            Log.Information("[Peer2Peer] {Mapper} {Host} -> {Address}", portMapper == PortMapper.Upnp ? "UPnP" : "NAT-PMP", 
                device.HostEndPoint.Address, new IPEndPoint(device.LocalAddress, _net.LocalPort));
        }
        catch { /* ignore */ }
    }

    private static async Task<NatDevice?> GetNat(PortMapper mapper, CancellationToken ct)
    {
        try
        {
            var discoverer = new NatDiscoverer();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(3));
            return await discoverer.DiscoverDeviceAsync(mapper, timeoutCts);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private async Task Loop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                _net.PollEvents();
                _net.NatPunchModule.PollEvents();
                WatchRoutes();
                WatchHeld();

                await Task.Delay(15, ct);
            }
            catch (OperationCanceledException) { /* normal */ }
            catch (Exception e) { Log.Error(e, "[Peer2Peer] Loop error"); }
        }
    }

    private async Task IntroduceLoop(CancellationToken ct)
    {
        await Task.Delay(1000, ct);
        // A failure waits before trying again, longer each time (2 s up to a minute), and is logged once with its
        // details, then only as a count: an unknown server address used to retry with no pause and write a stack
        // trace thousands of times a second.
        var failures = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await EnsureIntroduced(ct);
                if (failures > 0) Log.Information("[Peer2Peer] Introduction works again after {Count} failures", failures);
                failures = 0;
                await Task.Delay(IntroduceInterval, ct);
            }
            catch (OperationCanceledException) { /* normal */ }
            catch (Exception e)
            {
                failures++;
                if (failures == 1) Log.Error(e, "[Peer2Peer] Failed to introduce");
                else if (failures % 20 == 0) Log.Warning("[Peer2Peer] Still failing to introduce ({Count} tries): {Message}", failures, e.Message);
                try { await Task.Delay(TimeSpan.FromSeconds(Math.Min(60, 2 * failures)), ct); }
                catch (OperationCanceledException) { }
            }
        }
    }

    // What both apps must agree on: the packets, and how a direct message is framed.
    private string Schema => _codecs.Schema + "-2";

    // Tests only: a route to the other app without the server that introduces them.
    internal void Reach(IPEndPoint endpoint, string targetPeer)
    {
        var peer = _net.Connect(endpoint, $"{_peerId}|{targetPeer}|{Schema}");
        if (peer != null) peer.Tag = targetPeer;
    }

    internal int Port => _net.LocalPort;

    private void OnNatIntroduction(IPEndPoint endpoint, NatAddressType type, string token)
    {
        var parts = token.Split('|');
        if (parts.Length < 3) return;
        
        var targetPeer = parts.Skip(1).First(p => p != _peerId);
        Log.Debug("[Peer2Peer] NAT {Peer} -> {Address}",targetPeer, endpoint);

        var peer = _net.Connect(endpoint, $"{_peerId}|{targetPeer}|{Schema}");
        if (peer == null) return; // already awaiting
        peer.Tag = targetPeer;
    }

    private void OnConnectionRequest(ConnectionRequest request)
    {
        var token = request.Data.GetString();
        var parts = token.Split("|");
        if (parts.Length < 3) { request.Reject(); return; }
        var targetPeer = parts.First(p => p != _peerId);
        var schema = parts[2];
        if (!Schema.Equals(schema))
        {
            request.Reject(NetDataWriter.FromString(_peerId)); 
            return;
        }

        var peer = request.Accept();
        peer.Tag = targetPeer;
    }

    private bool IsIn(NetPeer peer) =>
        _joins == null || (!_held.ContainsKey(peer) && peer.Tag is string id && _joins.Allows(id));

    private void OnConnectionSuccess(NetPeer peer)
    {
        if (IsIn(peer)) { Welcome(peer); return; }
        _held[peer] = new();
        Log.Information("[Peer2Peer] {Peer} wants to join", peer.Tag);
    }

    private void WatchHeld()
    {
        foreach (var (peer, held) in _held)
        {
            if (peer.Tag is not string id) continue;
            switch (_joins!.Ask(id, peer))
            {
                case JoinGate.Answer.Yes:
                    _held.TryRemove(peer, out _);
                    Welcome(peer);
                    foreach (var data in held.Take()) Take(data);
                    break;
                case JoinGate.Answer.No:
                    _held.TryRemove(peer, out _);
                    _joins.Gone(id, peer);
                    Log.Information("[Peer2Peer] {Peer} was not let in", id);
                    peer.Disconnect(LeftPayload);
                    break;
            }
        }
    }

    private void Hold(NetPeer peer, NetPacketReader reader, DeliveryMethod method)
    {
        var data = reader.GetRemainingBytes();
        reader.Recycle();
        if (!_held.TryGetValue(peer, out var held) || peer.Tag is not string id) return;
        _joins!.Ask(id, peer);   // the name can come in the same poll as the link
        if (data[0] == (byte)Frame.Plain && _codecs.Decode(data, 1, data.Length - 1) is PeerTags tags
            && tags.Peers.FirstOrDefault(t => t.PeerId == id) is { } tag) _joins.Named(id, tag.Name);
        if (method is not (DeliveryMethod.Unreliable or DeliveryMethod.Sequenced)) held.Add(data);
    }

    private void Take(byte[] data)
    {
        var body = 1;
        if (data[0] == (byte)Frame.Numbered)
        {
            if (data.Length < 10) return;
            if (!IsNew(BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(1)), BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(5)))) return;
            body = 9;
        }
        else if (data[0] != (byte)Frame.Plain) return;
        Publish(_codecs.Decode(data, body, data.Length - body));
    }

    private void Welcome(NetPeer peer)
    {
        var peerId = peer.Tag as string ?? string.Empty;
        Log.Debug("[Peer2Peer] CON {Peer} -> {Address} (mtu {Mtu})", peerId, new IPEndPoint(peer.Address, peer.Port), peer.Mtu);

        if (!string.IsNullOrEmpty(peerId) && _connectWaiters.TryGetValue(peerId, out var tcs))
            tcs.TrySetResult(ConnectionResult.Success);
        
        var peers = new List<NetPeer>();
        _net.GetPeersNonAlloc(peers, ConnectionState.Any);

        var peerList = new PeerTags(peers
            .Where(p => p.Tag is string && IsIn(p))
            .Select(p => new PeerTags.Tag(
                (string)p.Tag,
                _peerNames.TryGetValue((string)p.Tag, out var peerName) ? peerName : string.Empty))
            .Prepend(new(_peerId, _selfName))
            .ToArray());

        var data = _codecs.Encode(peerList, (byte)Frame.Plain);
        if (data.Length == 0) return;
        peer.Send(data, DeliveryMethod.ReliableUnordered);
    }

    private void OnPeerDisconnected(NetPeer peer, DisconnectInfo info)
    {
        if (info.Reason == DisconnectReason.PeerToPeerConnection) return;
        var peerId = peer.Tag as string ?? string.Empty;
        Log.Debug("[Peer2Peer] DIS {PeerId} -> {Address} ({Reason})",
            peerId, new IPEndPoint(peer.Address, peer.Port), info.Reason);

        if (string.IsNullOrEmpty(peerId))
        {
            _held.TryRemove(peer, out _);
            return;
        }

        var wasIn = IsIn(peer);
        _held.TryRemove(peer, out _);
        _joins?.Gone(peerId, peer);

        var others = new List<NetPeer>();
        _net.GetPeersNonAlloc(others, ConnectionState.Connected);
        lock (_gate)
        {
            // Nobody left to send them to: after a new connection the snapshot brings the state.
            if (!others.Any(p => p != peer && p.Tag as string == peerId)) _pilots.TryRemove(peerId, out _);
            else if (_pilots.TryGetValue(peerId, out var pilot)) pilot.Scores.Remove(peer.Id);
        }

        // Clean up loss tracker on disconnect
        _lossTrackers.TryRemove(peerId, out _);
        if (wasIn && info.Reason == DisconnectReason.RemoteConnectionClose && IsLeft(info.AdditionalData))
        {
            Log.Debug("[Peer2Peer] LEFT {PeerId}", peerId);
            _peerLeft.OnNext(peerId);
        }

        if (info.Reason == DisconnectReason.ConnectionRejected)
        {
            if (_connectWaiters.TryGetValue(peerId, out var tcs))
                tcs.TrySetResult(ConnectionResult.Rejected);

            Log.Debug("[Peer2Peer] REJ {PeerId} {Reason}", peerId, "VERSION_MISMATCH");
            return;
        }

        // If we were waiting for this connection and it died -> fail
        if (_connectWaiters.TryGetValue(peerId, out var waiter))
            waiter.TrySetResult(ConnectionResult.Failed);
    }

    private void OnMessage(NetPeer peer, NetPacketReader reader, byte channel, DeliveryMethod method)
    {
        if (reader.AvailableBytes < 1) { reader.Recycle(); return; }
        // The routes to someone waiting are tested all the same: the test is not repeated later.
        if (!IsIn(peer) && (Frame)reader.PeekByte() is not (Frame.Test or Frame.TestBack)) { Hold(peer, reader, method); return; }
        switch ((Frame)reader.GetByte())
        {
            case Frame.Test when reader.AvailableBytes == 2:
                peer.Send([(byte)Frame.TestBack, reader.GetByte(), reader.GetByte()], Transport.ControlChannel, DeliveryMethod.Unreliable);
                reader.Recycle();
                return;
            case Frame.TestBack when reader.AvailableBytes == 2:
                var test = reader.GetByte();
                var n = reader.GetByte();
                reader.Recycle();
                lock (_gate)
                    if (peer.Tag is string from && _pilots.TryGetValue(from, out var pilot) && pilot.Test?.Id == test)
                        pilot.Test.Back(peer.Id, n, Environment.TickCount64);
                return;
            case Frame.Numbered when reader.AvailableBytes > 8:
                var instance = reader.GetUInt();
                var number = reader.GetUInt();
                if (!IsNew(instance, number)) { reader.Recycle(); return; }
                break;
            case Frame.Plain: break;
            default: reader.Recycle(); return;
        }

        var packet = _codecs.Decode(reader);
        if (packet == null)
        {
            Log.Error("[Peer2Peer] An error occurred while decoding message {Data}", reader.RawData);
            return;
        }
        Publish(packet);
    }

    private bool IsNew(uint instance, uint number)
    {
        if (!_received.TryGetValue(instance, out var received))
        {
            if (_received.Count > 32) _received.Clear();
            _received[instance] = received = new();
        }
        return received.IsNew(number);
    }

    private void Publish(object? packet)
    {
        if (packet == null) return;
        if (!_streams.TryGetValue(packet.GetType(), out var subjObj)) return;
        var onNextMethod = subjObj.GetType().GetMethod("OnNext");
        onNextMethod!.Invoke(subjObj, [packet]);
    }
    
    private void OnUnconnected(IPEndPoint remote, NetPacketReader reader, UnconnectedMessageType type)
    {
        if (type != UnconnectedMessageType.BasicMessage)
        {
            reader.Recycle();
            return;
        }

        var msg = reader.GetString();
        reader.Recycle();

        // REJECT|selfId|targetId|NOT_FOUND
        if (!msg.StartsWith("REJECT|", StringComparison.Ordinal)) return;

        var parts = msg.Split('|');
        if (parts.Length < 4) return;

        var selfId = parts[1];
        var targetId = parts[2];
        var reason = parts[3];

        Log.Debug("[Peer2Peer] REJ {PeerId} {Reason}", targetId, reason);
        // If Connect(targetId) is waiting — resolve immediately
        if (_connectWaiters.TryGetValue(targetId, out var tcs))
            tcs.TrySetResult(ConnectionResult.Failed);
    }

    private void OnPeerTags(PeerTags tags)
    {
        var peers = new List<NetPeer>();
        _net.GetPeersNonAlloc(peers, ConnectionState.Any);
        
        foreach (var tag in tags.Peers)
        {
            if (tag.PeerId == _peerId) continue;
            if (_autoConnect) _joins?.Allow(tag.PeerId);
            _peerNames.AddOrUpdate(tag.PeerId, tag.Name, (_, _) => tag.Name);
            
            // A peer's tag is set just after the poll thread creates it, so it can still be null here;
            // a throw on this pool thread would end the process.
            if (_autoConnect && !peers.Any(p => p.Tag as string == tag.PeerId)) AskIntroduce(tag.PeerId);
        }
    }

    public async Task<ConnectionResult> Connect(string target, CancellationToken ct)
    {
        if (target.Trim().Equals(_peerId, StringComparison.OrdinalIgnoreCase)) return ConnectionResult.Failed;
        _joins?.Allow(target);
        // Already connected?
        var peers = new List<NetPeer>();
        _net.GetPeersNonAlloc(peers, ConnectionState.Connected);
        if (peers.Any(p => (p.Tag as string) == target))
            return ConnectionResult.Success;

        var tcs = new TaskCompletionSource<ConnectionResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        if (!_connectWaiters.TryAdd(target, tcs))
            return ConnectionResult.Failed;

        _connectingCount.OnNext(Interlocked.Increment(ref _connecting));
        try
        {
            await EnsureIntroduced(ct).ConfigureAwait(false);

            AskIntroduce(target);

            using var reg = ct.Register(
                static s => ((TaskCompletionSource<ConnectionResult>)s!).TrySetResult(ConnectionResult.Failed),
                tcs);

            return await tcs.Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return ConnectionResult.Failed;
        }
        catch (InvalidOperationException)
        {
            return ConnectionResult.Failed;
        }
        catch (Exception e)
        {
            Log.Error(e, "[Peer2Peer] Connect failed");
            return ConnectionResult.Failed;
        }
        finally
        {
            _connectWaiters.TryRemove(target, out _);
            _connectingCount.OnNext(Interlocked.Decrement(ref _connecting));
        }
    }

    private static bool IsLeft(NetPacketReader? data)
    {
        if (data == null || data.AvailableBytes != LeftPayload.Length) return false;
        var bytes = new byte[LeftPayload.Length];
        data.GetBytes(bytes, bytes.Length);
        return bytes.AsSpan().SequenceEqual(LeftPayload);
    }

    public void Disconnect()
    {
        _net.DisconnectAll(LeftPayload, 0, LeftPayload.Length);
        _joins?.Clear();
        _net.TriggerUpdate();
    }

    public void DrainDisconnect(TimeSpan grace)
    {
        var waited = Stopwatch.StartNew();
        while (_net.GetPeersCount(ConnectionState.Any) > 0 && waited.Elapsed < grace)
            Thread.Sleep(5);
    }

    public void SendAll<TPacket>(TPacket packet, bool unreliable = false) where TPacket : notnull =>
        SendAll(packet, unreliable ? Delivery.Sequenced : Delivery.Reliable);

    public void SendAll<TPacket>(TPacket packet, Delivery delivery) where TPacket : notnull
    {
        var data = _codecs.Encode(packet, (byte)Frame.Plain);
        if (data.Length == 0) return;
        var (channel, method) = Transport.Map(delivery);
        lock (_gate)
        {
            var links = new List<NetPeer>();
            _net.GetPeersNonAlloc(links, ConnectionState.Connected);
            links.RemoveAll(p => !IsIn(p));
            if (links.Count == 0) return;

            var number = 0u;
            if (delivery is Delivery.Reliable or Delivery.Bulk)
            {
                number = ++_number;
                var numbered = new byte[data.Length + 8];
                numbered[0] = (byte)Frame.Numbered;
                BinaryPrimitives.WriteUInt32LittleEndian(numbered.AsSpan(1), _instance);
                BinaryPrimitives.WriteUInt32LittleEndian(numbered.AsSpan(5), number);
                data.AsSpan(1).CopyTo(numbered.AsSpan(9));
                data = numbered;
            }
            foreach (var link in links.Where(p => p.Tag is not string)) link.Send(data, channel, method);
            foreach (var routes in links.Where(p => p.Tag is string).GroupBy(p => (string)p.Tag))
            {
                var pilot = _pilots.GetOrAdd(routes.Key, _ => new());
                var link = RouteTo(routes.Key, pilot, routes.ToArray());
                if (number == 0) { link.Send(data, channel, method); continue; }
                pilot.Waiting[number] = new(data, channel, method);
                link.SendWithDeliveryEvent(data, channel, method, (pilot, number));
            }
        }
    }

    // What the first byte of a direct message says.
    private enum Frame : byte { Plain, Numbered, Test, TestBack }

    private sealed record Unconfirmed(byte[] Data, byte Channel, DeliveryMethod Method);

    // The same pilot can be reached over several routes at once: both PCs in one home or VPN (their local, router
    // and internet addresses all answer), or a router that opens a second port. Messages take one of them, so a
    // press arrives once.
    private sealed class Pilot
    {
        public int? Route;
        public readonly SortedDictionary<uint, Unconfirmed> Waiting = [];
        public readonly Dictionary<int, Routes.Score> Scores = [];
        public RouteTest? Test;
        public int[] Seen = [];
        public long SeenAt;
    }

    private readonly Lock _gate = new();
    private readonly ConcurrentDictionary<string, Pilot> _pilots = new(StringComparer.Ordinal);
    private readonly uint _instance = (uint)System.Random.Shared.NextInt64(1, uint.MaxValue);
    private readonly Dictionary<uint, Received> _received = [];   // poll thread only
    private uint _number;
    private byte _tests;
    // Routes come up one after the other: this long without a new one, and they are tested together.
    private const int SettleMs = 800;

    private static Routes.Route Of(Pilot pilot, NetPeer p) =>
        new(p.Id, (int)p.TimeSinceLastPacket, pilot.Scores.TryGetValue(p.Id, out var score) ? score : null);

    private NetPeer RouteTo(string id, Pilot pilot, NetPeer[] links, int? take = null)
    {
        var route = take ?? Routes.Pick(links.Select(p => Of(pilot, p)).ToArray(), pilot.Route);
        var link = links.First(p => p.Id == route);
        if (pilot.Route == route) return link;
        var changed = pilot.Route != null;
        pilot.Route = route;
        if (!changed) return link;
        foreach (var (number, m) in pilot.Waiting) link.SendWithDeliveryEvent(m.Data, m.Channel, m.Method, (pilot, number));
        Log.Information("[Peer2Peer] Route to {Peer} is now {Address}, {Count} message(s) sent again",
            id, new IPEndPoint(link.Address, link.Port), pilot.Waiting.Count);
        return link;
    }

    private void OnDelivered(NetPeer peer, object userData)
    {
        if (userData is not ValueTuple<Pilot, uint> sent) return;
        lock (_gate) sent.Item1.Waiting.Remove(sent.Item2);
    }

    // Tests the routes to a pilot when there are several, and leaves one that went quiet even when nothing is
    // being sent.
    private void WatchRoutes()
    {
        lock (_gate)
        {
            var links = new List<NetPeer>();
            _net.GetPeersNonAlloc(links, ConnectionState.Connected);
            foreach (var routes in links.Where(p => p.Tag is string).GroupBy(p => (string)p.Tag))
            {
                var pilot = _pilots.GetOrAdd(routes.Key, _ => new());
                var all = routes.ToArray();
                if (all.Length < 2) { RouteTo(routes.Key, pilot, all); pilot.Seen = [all[0].Id]; pilot.Test = null; continue; }
                var now = Environment.TickCount64;
                var ids = all.Select(p => p.Id).Order().ToArray();
                if (!ids.SequenceEqual(pilot.Seen)) { pilot.Seen = ids; pilot.SeenAt = now; pilot.Test = null; }   // all of them in one test
                RouteTo(routes.Key, pilot, all);

                if (pilot.Test == null)
                {
                    if (now - pilot.SeenAt < SettleMs || ids.All(pilot.Scores.ContainsKey)) continue;
                    pilot.Test = new(++_tests, ids, now);
                }
                var test = pilot.Test;
                foreach (var n in test.Due(now))
                    foreach (var link in all) link.Send([(byte)Frame.Test, test.Id, n], Transport.ControlChannel, DeliveryMethod.Unreliable);
                if (!test.Done(now)) continue;

                pilot.Test = null;
                pilot.Scores.Clear();
                // Not LiteNetLib's ping: right after connecting it's the average of one or two, often far off.
                foreach (var link in all) pilot.Scores[link.Id] = new(test.Lost(link.Id), test.Trip(link.Id));
                var alive = all.Select(p => Of(pilot, p)).Where(r => r.QuietMs < Routes.Quiet).ToArray();
                var best = alive.Length > 0 ? Routes.Best(alive) : pilot.Route;
                Log.Information("[Peer2Peer] Routes to {Peer}: {Routes}", routes.Key, string.Join("; ", all.Select(p =>
                    $"{new IPEndPoint(p.Address, p.Port)} lost {test.Lost(p.Id)} of {RouteTest.Count}, ping {(test.Lost(p.Id) < RouteTest.Count ? test.Trip(p.Id) : "-")} ms{(p.Id == best ? " (taken)" : "")}")));
                RouteTo(routes.Key, pilot, all, best);
            }
        }
    }

    // The route the messages to this pilot take, for the list of pilots.
    private NetPeer Shown(IGrouping<string, NetPeer> routes) =>
        routes.OrderByDescending(p => p.ConnectionState != ConnectionState.Outgoing)
            .ThenByDescending(p => _pilots.TryGetValue(routes.Key, out var pilot) && pilot.Route == p.Id).First();

    // The pilots a message sent now reaches directly: connected, and heard from in the last seconds.
    public IReadOnlyCollection<string> Reached()
    {
        var links = new List<NetPeer>();
        _net.GetPeersNonAlloc(links, ConnectionState.Connected);
        return links.Where(p => p.Tag is string && IsIn(p) && p.TimeSinceLastPacket < Routes.Quiet).Select(p => (string)p.Tag).ToHashSet(StringComparer.Ordinal);
    }

    public IObservable<TPacket> Stream<TPacket>() =>
        ((IObservable<TPacket>)_streams.GetOrAdd(typeof(TPacket), _ => new Subject<TPacket>()))
        .ObserveOn(TaskPoolScheduler.Default);

    public void RegisterPacket<TPacket, TCodec>()
        where TPacket : notnull
        where TCodec : IPacketCodec<TPacket>, new() =>
        _codecs.Add<TPacket, TCodec>();
    
    private async Task<IPEndPoint?> ResolveStunEndpoint(CancellationToken ct)
    {
        try
        {
            var ips = await Dns.GetHostAddressesAsync(_host, ct);
            var ip = ips.FirstOrDefault(x =>
                x.AddressFamily is AddressFamily.InterNetworkV6 or AddressFamily.InterNetwork);
            return ip is null ? null : new IPEndPoint(ip, StunPort);
        }
        catch
        {
            return null;
        }
    }

    private async Task EnsureIntroduced(CancellationToken ct)
    {
        if (_stunEndpoint is null)
            _stunEndpoint = await ResolveStunEndpoint(ct);

        if (_stunEndpoint is null)
            throw new InvalidOperationException("STUN endpoint resolution failed");
        _net.NatPunchModule.SendNatIntroduceRequest(_stunEndpoint, _peerId);
    }

    private void AskIntroduce(string targetPeerId)
    {
        if (_stunEndpoint == null) return;
        _net.SendUnconnectedMessage(NetDataWriter.FromString($"CALL|{_peerId}|{targetPeerId}"), _stunEndpoint);
        Log.Debug("[Peer2Peer] DIR {SelfId} -> {TargetId}", _peerId, targetPeerId);
    }
}
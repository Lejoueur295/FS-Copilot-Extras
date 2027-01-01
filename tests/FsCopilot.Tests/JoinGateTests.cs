namespace FsCopilot.Tests;

using System.Collections.Concurrent;
using System.Net;
using System.Reactive.Linq;
using FsCopilot.Network;
using LiteNetLib;
using LiteNetLib.Utils;

public class JoinGateTests
{
    private DateTime _now = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private readonly JoinGate _gate;
    private IReadOnlyList<JoinGate.Request> _asked = [];

    public JoinGateTests()
    {
        _gate = new(() => _now);
        _gate.Requests.Subscribe(r => _asked = r);
    }

    [Fact]
    public void A_pilot_waits_until_accepted()
    {
        Assert.Equal(JoinGate.Answer.Wait, _gate.Ask("A", this));
        Assert.Empty(_asked);   // the name is still on its way
        _gate.Named("A", "Ann\n");
        _gate.Ask("A", this);
        Assert.Equal([new("A", "Ann")], _asked);
        _gate.Accept("A");
        Assert.Equal(JoinGate.Answer.Yes, _gate.Ask("A", this));
        Assert.Empty(_asked);
    }

    [Fact]
    public void A_refused_pilot_can_ask_again_after_a_minute()
    {
        _gate.Ask("A", this);
        _gate.Refuse("A");
        Assert.Equal(JoinGate.Answer.No, _gate.Ask("A", this));
        _now += JoinGate.RefusedFor;
        Assert.Equal(JoinGate.Answer.Wait, _gate.Ask("A", this));
    }

    [Fact]
    public void No_answer_is_a_no_until_they_come_again()
    {
        _gate.Ask("A", this);
        _now += JoinGate.Patience;
        Assert.Equal(JoinGate.Answer.No, _gate.Ask("A", this));
        _gate.Accept("A");   // too late
        Assert.False(_gate.Allows("A"));
        _gate.Gone("A", this);
        Assert.Equal(JoinGate.Answer.Wait, _gate.Ask("A", this));
    }

    [Fact]
    public void The_question_goes_with_the_last_link()
    {
        object one = new(), two = new();
        _gate.Ask("A", one); _gate.Ask("A", two);
        _now += JoinGate.NameWait;
        _gate.Ask("A", one);
        Assert.Single(_asked);
        _gate.Gone("A", one);
        Assert.Single(_asked);
        _gate.Gone("A", two);
        Assert.Empty(_asked);
    }

    [Fact]
    public void Leaving_forgets_everyone()
    {
        _gate.Allow("A");
        _gate.Clear();
        Assert.Equal(JoinGate.Answer.Wait, _gate.Ask("A", this));
    }
}

// Real network ends on this PC.
public class JoinGateLiveTests
{
    private record Msg(int N) { public class Codec : IPacketCodec<Msg> { public void Encode(Msg p, BinaryWriter bw) => bw.Write(p.N); public Msg Decode(BinaryReader br) => new(br.ReadInt32()); } }

    private sealed class End
    {
        public readonly INetwork Net;
        public readonly ConcurrentQueue<int> Got = new();
        public volatile string[] Peers = [];
        public volatile int Left;
        public volatile IReadOnlyList<JoinGate.Request> Asked = [];
        public End(INetwork net, JoinGate gate)
        {
            Net = net;
            net.RegisterPacket<Msg, Msg.Codec>();
            net.Stream<Msg>().Subscribe(m => Got.Enqueue(m.N));
            net.Peers.Subscribe(p => Peers = p.Where(x => x.Connected).Select(x => x.PeerId).Order().ToArray());
            net.PeerLeft.Subscribe(_ => Left++);
            gate.Requests.Subscribe(r => Asked = r);
        }
    }

    private static void Until(Func<bool> done, string what)
    {
        for (var i = 0; i < 800; i++) { if (done()) return; Thread.Sleep(10); }
        Assert.Fail(what);
    }

    private static void Waits(End host, End guest)
    {
        Until(() => host.Asked.Count == 1, "not asked");
        Assert.Equal(new("GUEST001", "Guest"), host.Asked[0]);
        guest.Net.SendAll(new Msg(1)); host.Net.SendAll(new Msg(2));
        Thread.Sleep(1500);
        Assert.Empty(host.Got); Assert.Empty(guest.Got); Assert.Empty(host.Peers);
    }

    private static void In(End host, End guest)
    {
        Until(() => host.Peers is ["GUEST001"], "not shown");
        Until(() => host.Got.Contains(1), "what was sent on joining is lost");
        guest.Net.SendAll(new Msg(3)); host.Net.SendAll(new Msg(4));
        Until(() => host.Got.Contains(3) && guest.Got.Contains(4), "not connected");
        Assert.DoesNotContain(2, guest.Got);
    }

    private static void Out(End host, End guest)
    {
        Until(() => guest.Left > 0, "not told");
        guest.Net.SendAll(new Msg(5));
        Thread.Sleep(1200);
        Assert.Empty(host.Got); Assert.Empty(host.Peers); Assert.Equal(0, host.Left);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Direct(bool accept)
    {
        JoinGate hostGate = new(), guestGate = new();
        using var h = new P2PNetwork("127.0.0.1", "HOST0001", "Host", false, true, hostGate);
        using var g = new P2PNetwork("127.0.0.1", "GUEST001", "Guest", false, true, guestGate);
        End host = new(h, hostGate), guest = new(g, guestGate);
        guestGate.Allow("HOST0001");   // as Connect does
        g.Reach(new(IPAddress.Loopback, h.Port), "HOST0001");
        Waits(host, guest);
        if (accept) { hostGate.Accept("GUEST001"); In(host, guest); }
        else { hostGate.Refuse("GUEST001"); Out(host, guest); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task By_address(bool accept)
    {
        JoinGate hostGate = new(), guestGate = new();
        using var h = new DirectNetwork("HOST0001", "Host", 0, "127.0.0.1", hostGate);
        using var g = new DirectNetwork("GUEST001", "Guest", 0, "127.0.0.1", guestGate);
        End host = new(h, hostGate), guest = new(g, guestGate);
        Assert.Equal(ConnectionResult.Success, await g.Connect($"127.0.0.1:{h.Port}", CancellationToken.None));
        Waits(host, guest);
        if (accept) { hostGate.Accept("GUEST001"); In(host, guest); }
        else { hostGate.Refuse("GUEST001"); Out(host, guest); }
    }

    [Fact]
    public async Task By_address_a_third_pilot_is_asked_about_once()
    {
        JoinGate a = new(), b = new(), c = new();
        using var na = new DirectNetwork("AAAA0001", "A", 0, "127.0.0.1", a);
        using var nb = new DirectNetwork("BBBB0001", "B", 0, "127.0.0.1", b);
        using var nc = new DirectNetwork("CCCC0001", "C", 0, "127.0.0.1", c);
        End ea = new(na, a), eb = new(nb, b), ec = new(nc, c);
        a.Allow("BBBB0001");
        await nb.Connect($"127.0.0.1:{na.Port}", CancellationToken.None);
        Until(() => ea.Peers.Length == 1 && eb.Peers.Length == 1, "two not connected");
        var askedB = 0;
        b.Requests.Subscribe(r => { if (r.Count > 0) Interlocked.Increment(ref askedB); });
        await nc.Connect($"127.0.0.1:{na.Port}", CancellationToken.None);
        Until(() => ea.Asked.Count == 1, "not asked");
        Assert.Single(eb.Peers);
        a.Accept("CCCC0001");
        Until(() => ea.Peers.Length == 2 && eb.Peers.Length == 2 && ec.Peers.Length == 2, "not everyone with everyone");
        Assert.Equal(0, askedB);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task By_the_relay(bool accept)
    {
        using var relay = new SmallRelay();
        JoinGate hostGate = new(), guestGate = new();
        using var h = new RelayNetwork("127.0.0.1", "HOST0001", "Host", false, hostGate, relay.Port, true);
        using var g = new RelayNetwork("127.0.0.1", "GUEST001", "Guest", false, guestGate, relay.Port, true);
        End host = new(h, hostGate), guest = new(g, guestGate);
        Until(() => relay.Count == 2, "no relay");
        Assert.Equal(ConnectionResult.Success, await g.Connect("HOST0001", CancellationToken.None));
        Waits(host, guest);
        if (accept) { hostGate.Accept("GUEST001"); In(host, guest); }
        else { hostGate.Refuse("GUEST001"); Out(host, guest); }
    }

    [Fact]
    public async Task By_the_relay_refusing_one_keeps_the_other()
    {
        using var relay = new SmallRelay();
        JoinGate hostGate = new(), guestGate = new(), otherGate = new();
        using var h = new RelayNetwork("127.0.0.1", "HOST0001", "Host", false, hostGate, relay.Port, true);
        using var g = new RelayNetwork("127.0.0.1", "GUEST001", "Guest", false, guestGate, relay.Port, true);
        using var o = new RelayNetwork("127.0.0.1", "OTHER001", "Other", false, otherGate, relay.Port, true);
        End host = new(h, hostGate), guest = new(g, guestGate), other = new(o, otherGate);
        Until(() => relay.Count == 3, "no relay");
        hostGate.Allow("GUEST001");
        await g.Connect("HOST0001", CancellationToken.None);
        Until(() => host.Peers.Length == 1, "two not connected");
        await o.Connect("HOST0001", CancellationToken.None);
        Until(() => host.Asked.Count == 1, "not asked");
        hostGate.Refuse("OTHER001");
        Until(() => other.Left > 0, "not told");
        Thread.Sleep(500);
        guest.Net.SendAll(new Msg(6)); host.Net.SendAll(new Msg(7)); other.Net.SendAll(new Msg(8));
        Until(() => host.Got.Contains(6) && guest.Got.Contains(7), "the other one was lost");
        Assert.DoesNotContain(8, host.Got);
        Assert.DoesNotContain(7, other.Got);
        Assert.Equal(["GUEST001"], host.Peers);
        Assert.Equal(0, host.Left);
    }

    // The linking and passing on that FsCopilot.Discovery's relay does.
    private sealed class SmallRelay : IDisposable
    {
        private readonly NetManager _net;
        private readonly CancellationTokenSource _cts = new();
        private readonly Dictionary<string, NetPeer> _ids = [];
        private readonly HashSet<(string, string)> _links = [];
        public int Port => _net.LocalPort;
        public int Count => _net.ConnectedPeersCount;

        public SmallRelay()
        {
            var on = new EventBasedNetListener();
            _net = new(on) { ChannelsCount = 4 };
            on.ConnectionRequestEvent += r =>
            {
                var id = r.Data.GetString().Split(';').First(p => p.StartsWith("pid="))[4..];
                var peer = r.Accept();
                peer.Tag = id; _ids[id] = peer;
            };
            on.NetworkReceiveEvent += (from, reader, channel, method) =>
            {
                var self = (string)from.Tag;
                var data = reader.GetRemainingBytes();
                if (data[0] == 1) { foreach (var to in Linked(self)) _ids[to].Send(data, channel, method); return; }
                if (data[1] == 1)
                {
                    var target = new NetDataReader(data, 2, data.Length).GetString();
                    if (_links.Contains((self, target))) return;
                    _links.Add((self, target)); _links.Add((target, self));
                    Tell(self, 10, target); Tell(target, 10, self);
                }
                if (data[1] != 2) return;
                foreach (var to in Linked(self)) { _links.Remove((self, to)); _links.Remove((to, self)); Tell(to, 11, self, "PEER_LEFT", ""); }
                Tell(self, 11, "*", "LEFT_ALL", "");
            };
            _net.Start(IPAddress.Loopback, IPAddress.IPv6Loopback, 0);
            _ = Task.Run(async () => { while (!_cts.IsCancellationRequested) { _net.PollEvents(); await Task.Delay(5); } });
        }

        private string[] Linked(string id) => _links.Where(l => l.Item1 == id).Select(l => l.Item2).ToArray();

        private void Tell(string to, byte type, params string[] words)
        {
            var w = new NetDataWriter();
            w.Put((byte)0); w.Put(type);
            foreach (var x in words) w.Put(x);
            _ids[to].Send(w, 0, DeliveryMethod.ReliableOrdered);
        }

        public void Dispose() { _cts.Cancel(); Thread.Sleep(20); _net.Stop(); }
    }
}

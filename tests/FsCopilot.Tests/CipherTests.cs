namespace FsCopilot.Tests;

using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Reactive.Linq;
using System.Text;
using FsCopilot.Network;
using LiteNetLib;
using LiteNetLib.Utils;

public class CipherTests
{
    // A pilot without a network: what it sends goes into Out.
    private sealed class Pilot
    {
        public readonly Cipher Cipher = new();
        public readonly List<byte[]> Out = [];
        public readonly List<string> Read = [];
        public void Get(byte[] data, bool keep = true) => Cipher.Take(this, data, keep, Out.Add, (_, m) => Read.Add(Encoding.UTF8.GetString(m)));
        public byte[] Say(string text, params byte[] prefix) => Cipher.Seal(Encoding.UTF8.GetBytes(text), prefix);
        public byte[] Sent() { var one = Assert.Single(Out); Out.Clear(); return one; }
    }

    private static void Meet(Pilot a, Pilot b)
    {
        b.Get(a.Cipher.Hello()); a.Get(b.Sent());
        a.Get(b.Cipher.Hello()); b.Get(a.Sent());
    }

    [Fact]
    public void One_message_is_read_by_everyone_who_has_the_key()
    {
        Pilot a = new(), b = new(), c = new(), stranger = new();
        Meet(a, b); Meet(a, c);
        var data = a.Say("gear down");
        Assert.DoesNotContain("gear", Encoding.Latin1.GetString(data));
        Assert.Equal("gear down".Length + Cipher.Overhead, data.Length);
        foreach (var p in new[] { b, c, stranger }) p.Get(data);
        Assert.Equal(["gear down"], b.Read); Assert.Equal(["gear down"], c.Read); Assert.Empty(stranger.Read);
        a.Get(b.Say("yes"));
        Assert.Equal(["yes"], a.Read);
    }

    [Fact]
    public void What_the_network_has_to_read_stays_in_front()
    {
        Pilot a = new(), b = new();
        Meet(a, b);
        var data = a.Say("x", 1, 2, 3);
        Assert.Equal([1, 2, 3], data[..3]);
        b.Get(data[3..]);
        Assert.Equal(["x"], b.Read);
    }

    [Fact]
    public void A_message_before_its_key_waits_and_keeps_its_order()
    {
        Pilot a = new(), b = new();
        b.Get(a.Say("1")); b.Get(a.Say("2")); b.Get(a.Say("lost"), keep: false);
        Assert.Empty(b.Read);
        a.Get(b.Sent());   // it asked, once
        b.Get(a.Sent());
        b.Get(a.Say("3"));
        Assert.Equal(["1", "2", "3"], b.Read);
    }

    [Fact]
    public void What_came_over_a_lost_link_is_forgotten()
    {
        Pilot a = new(), b = new();
        b.Get(a.Say("1"));
        b.Cipher.Forget(b);
        a.Get(b.Sent()); b.Get(a.Sent());
        Assert.Empty(b.Read);
    }

    [Fact]
    public void A_changed_or_repeated_message_is_left_out()
    {
        Pilot a = new(), b = new();
        Meet(a, b);
        var data = a.Say("flaps 2");
        for (var i = 5; i < data.Length; i++) { var bad = data.ToArray(); bad[i] ^= 1; b.Get(bad); }
        Assert.Empty(b.Read);
        b.Get(data); b.Get(data);
        Assert.Single(b.Read);
    }

    [Fact]
    public void Messages_may_overtake_each_other()
    {
        Pilot a = new(), b = new();
        Meet(a, b);
        var all = Enumerable.Range(0, 70000).Select(n => a.Say($"{n}")).ToArray();
        b.Get(all[2]); b.Get(all[0]); b.Get(all[60000]); b.Get(all[1]); b.Get(all[0]); b.Get(all[60000]);
        b.Get(all[69999]); b.Get(all[3]);   // that one is too old to tell
        b.Get(all[65000]); b.Get(all[65000]);
        Assert.Equal(["2", "0", "60000", "1", "69999", "65000"], b.Read);
    }

    [Fact]
    public void The_key_is_for_one_pilot_only()
    {
        Pilot a = new(), b = new(), c = new();
        a.Get(b.Cipher.Hello());
        var key = a.Sent();
        c.Get(key);
        b.Get([.. key[..^1], (byte)(key[^1] ^ 1)]);
        foreach (var p in new[] { b, c }) { p.Get(a.Say("x"), keep: false); Assert.Empty(p.Read); }
        b.Get(key); b.Get(a.Say("y"));
        Assert.Equal(["y"], b.Read);
    }

    [Fact]
    public void Nonsense_is_ignored()
    {
        Pilot a = new(), b = new();
        Meet(a, b);
        var random = new System.Random(3);
        for (var i = 0; i < 3000; i++)
        {
            var data = new byte[i % 220];
            random.NextBytes(data);
            if (data.Length > 0) data[0] = (byte)(i % 4);
            b.Get(data, i % 2 == 0);
        }
        b.Get([0, .. new byte[64]]);   // not a point on the curve
        b.Get(a.Say("still here"));
        Assert.Equal(["still here"], b.Read);
    }

    [Fact]
    public async Task Everyone_can_send_at_once()
    {
        Pilot a = new(), b = new();
        Meet(a, b);
        var all = new ConcurrentBag<byte[]>();
        await Task.WhenAll(Enumerable.Range(0, 8).Select(t => Task.Run(() => { for (var i = 0; i < 500; i++) all.Add(a.Say($"{t}:{i}")); })));
        foreach (var m in all) b.Get(m);
        Assert.Equal(4000, b.Read.Distinct().Count());
    }
}

// Real network ends on this PC. What travels is recorded and searched for the text that was sent.
public class CipherLiveTests
{
    private const string Secret = "CLEARED TO LAND 27L", Name = "Secret Pilot";
    private record Msg(string Text) { public class Codec : IPacketCodec<Msg> { public void Encode(Msg p, BinaryWriter bw) => bw.Write(p.Text); public Msg Decode(BinaryReader br) => new(br.ReadString()); } }

    private sealed class End
    {
        public readonly INetwork Net;
        public readonly ConcurrentQueue<string> Got = new();
        public volatile string[] Names = [];
        public End(INetwork net)
        {
            Net = net;
            net.RegisterPacket<Msg, Msg.Codec>();
            net.Stream<Msg>().Subscribe(m => Got.Enqueue(m.Text));
            net.Peers.Subscribe(p => Names = p.Where(x => x.Connected).Select(x => x.Name).Order().ToArray());
        }
    }

    private static void Until(Func<bool> done, string what)
    {
        for (var i = 0; i < 800; i++) { if (done()) return; Thread.Sleep(10); }
        Assert.Fail(what);
    }

    private static void Talk(End a, End b, ConcurrentQueue<byte[]> wire)
    {
        Until(() => a.Names is [Name] && b.Names is [Name], "the names didn't come");
        foreach (var delivery in Enum.GetValues<Delivery>())
        {
            a.Net.SendAll(new Msg($"{Secret} {delivery}"), delivery);
            b.Net.SendAll(new Msg($"{Secret} {delivery}"), delivery);
            Until(() => a.Got.Contains($"{Secret} {delivery}") && b.Got.Contains($"{Secret} {delivery}"), $"{delivery} didn't come");
        }
        Assert.True(wire.Count > 8);
        Assert.DoesNotContain(wire, w => Encoding.Latin1.GetString(w) is var t && (t.Contains(Secret) || t.Contains(Name)));
    }

    // Passes on everything for that port and writes it down.
    private sealed class Wire : IDisposable
    {
        private readonly UdpClient _in = new(new IPEndPoint(IPAddress.Loopback, 0)), _out = new(new IPEndPoint(IPAddress.Loopback, 0));
        private IPEndPoint? _from;
        public readonly ConcurrentQueue<byte[]> Seen = new();
        public IPEndPoint At => (IPEndPoint)_in.Client.LocalEndPoint!;
        public Wire(int port)
        {
            var to = new IPEndPoint(IPAddress.Loopback, port);
            _ = Pump(_in, r => { _from = r.RemoteEndPoint; return (_out, to); });
            _ = Pump(_out, _ => (_in, _from!));
        }
        private async Task Pump(UdpClient socket, Func<UdpReceiveResult, (UdpClient, IPEndPoint)> where)
        {
            while (true)
            {
                UdpReceiveResult r;
                try { r = await socket.ReceiveAsync(); } catch (SocketException) { continue; } catch (Exception) { return; }
                Seen.Enqueue(r.Buffer);
                var (via, to) = where(r);
                try { await via.SendAsync(r.Buffer, to); } catch (Exception) { }
            }
        }
        public void Dispose() { _in.Dispose(); _out.Dispose(); }
    }

    [Fact]
    public void Direct()
    {
        using var a = new P2PNetwork("127.0.0.1", "AAAA0001", Name, false, true);
        using var b = new P2PNetwork("127.0.0.1", "BBBB0001", Name, false, true);
        End ea = new(a), eb = new(b);
        using var wire = new Wire(b.Port);
        a.Reach(wire.At, "BBBB0001");
        Talk(ea, eb, wire.Seen);
    }

    [Fact]
    public async Task By_address()
    {
        using var a = new DirectNetwork("AAAA0001", Name, 0, "127.0.0.1");
        using var b = new DirectNetwork("BBBB0001", Name, 0, "127.0.0.1");
        End ea = new(a), eb = new(b);
        using var wire = new Wire(b.Port);
        Assert.Equal(ConnectionResult.Success, await a.Connect($"127.0.0.1:{wire.At.Port}", CancellationToken.None));
        Talk(ea, eb, wire.Seen);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task By_the_relay(int version)
    {
        using var relay = new PassingOn(version);
        using var a = new RelayNetwork("127.0.0.1", "AAAA0001", Name, false, relay.Port, true);
        using var b = new RelayNetwork("127.0.0.1", "BBBB0001", Name, false, relay.Port, true);
        using var c = new RelayNetwork("127.0.0.1", "CCCC0001", Name, false, relay.Port, true);
        End ea = new(a), eb = new(b), ec = new(c);
        Until(() => relay.Count == 3, "no relay");
        Assert.Equal(ConnectionResult.Success, await a.Connect("BBBB0001", CancellationToken.None));
        Talk(ea, eb, relay.Seen);

        // a third one later, and what they send first is there too
        Assert.Equal(ConnectionResult.Success, await c.Connect("AAAA0001", CancellationToken.None));
        ec.Net.SendAll(new Msg("first"));
        Until(() => ea.Got.Contains("first"), "the first message is lost");
        ea.Net.SendAll(new Msg("to both"));
        Until(() => eb.Got.Contains("to both") && ec.Got.Contains("to both"), "not everyone got it");
        Assert.Single(ea.Got, t => t == "first");
    }

    // The linking and passing on that FsCopilot.Discovery's relay does, in both versions of its protocol.
    private sealed class PassingOn : IDisposable
    {
        private readonly NetManager _net;
        private readonly int _version;
        private readonly CancellationTokenSource _cts = new();
        private readonly ConcurrentDictionary<string, NetPeer> _ids = new();
        private readonly HashSet<(string, string)> _links = [];
        public readonly ConcurrentQueue<byte[]> Seen = new();
        public int Port => _net.LocalPort;
        public int Count => _net.ConnectedPeersCount;

        public PassingOn(int version)
        {
            _version = version;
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
                Seen.Enqueue(data);
                if (version == 1 ? channel != 0 : data[0] == 1)
                {
                    foreach (var (_, to) in _links.Where(l => l.Item1 == self)) _ids[to].Send(data, channel, method);
                    return;
                }
                var body = version == 1 ? 0 : 1;
                // the first try is in version 2
                if (data[body] != 1) { if (version == 1) Tell(self, 255, "", "PROTOCOL_ERROR", ""); return; }
                var target = new NetDataReader(data, body + 1, data.Length).GetString();
                if (!_links.Add((self, target))) return;
                _links.Add((target, self));
                Tell(self, 10, target); Tell(target, 10, self);
            };
            _net.Start(IPAddress.Loopback, IPAddress.IPv6Loopback, 0);
            _ = Task.Run(async () => { while (!_cts.IsCancellationRequested) { _net.PollEvents(); await Task.Delay(5); } });
        }

        private void Tell(string to, byte type, params string[] words)
        {
            var w = new NetDataWriter();
            if (_version > 1) w.Put((byte)0);
            w.Put(type);
            foreach (var x in words) w.Put(x);
            _ids[to].Send(w, 0, DeliveryMethod.ReliableOrdered);
        }

        public void Dispose() { _cts.Cancel(); Thread.Sleep(20); _net.Stop(); }
    }
}

namespace FsCopilot.Tests;

using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using FsCopilot.Audio;
using FsCopilot.Network;
using FsCopilot.Simulation;
using Xunit;

[Collection("Definitions folder")]
public class PassengerTests
{
    private const string A = "PILOTAAA", B = "PILOTBBB", P = "PAXXXXXX";

    // Every PC linked to every other one, as the real networks end up.
    private sealed class Hub { public readonly List<Wire> Pcs = []; }

    private sealed class Wire(Hub hub, string id) : INetwork
    {
        private readonly Subject<object> _in = new();
        private readonly BehaviorSubject<ICollection<Peer>> _peers = new(Array.Empty<Peer>());
        public readonly List<object> Sent = [];
        public string? Asked;
        public readonly Subject<string> Left = new();
        public IObservable<ICollection<Peer>> Peers => _peers;
        public IObservable<bool> Connecting => Observable.Return(false);
        public IObservable<string> PeerLeft => Left;
        public Task<ConnectionResult> Connect(string target, CancellationToken ct)
        {
            Asked = target;
            if (hub.Pcs.All(x => x.Id != target)) return Task.FromResult(ConnectionResult.Failed);
            hub.Pcs.Add(this);
            foreach (var pc in hub.Pcs.ToArray()) pc.Tell();
            return Task.FromResult(ConnectionResult.Success);
        }
        public string Id => id;
        public void Tell() => _peers.OnNext(hub.Pcs.Where(x => x != this).Select(x => new Peer(x.Id, x.Id, 20, 0, Peer.TransportKind.Direct, true)).ToArray());
        public void Disconnect()
        {
            hub.Pcs.Remove(this);
            _peers.OnNext(Array.Empty<Peer>());
            foreach (var pc in hub.Pcs.ToArray()) { pc.Left.OnNext(id); pc.Tell(); }
        }
        public void DrainDisconnect(TimeSpan grace) { }
        public void SendAll<TPacket>(TPacket packet, bool unreliable = false) where TPacket : notnull
        {
            Sent.Add(packet);
            foreach (var pc in hub.Pcs.Where(x => x != this).ToArray()) pc._in.OnNext(packet);
        }
        public void SendAll<TPacket>(TPacket packet, Delivery delivery) where TPacket : notnull => SendAll(packet);
        public void RegisterPacket<TPacket, TCodec>() where TPacket : notnull where TCodec : IPacketCodec<TPacket>, new() { }
        public IObservable<TPacket> Stream<TPacket>() => _in.OfType<TPacket>();
        public void ResetPacketLoss() { }
    }

    private sealed class Pc : IDisposable
    {
        public readonly Wire Wire;
        public readonly CrewNetwork Net;
        public ICollection<Peer> Peers = [];
        private readonly IDisposable _sub;
        public Pc(Hub hub, string id)
        {
            Wire = new(hub, id);
            Net = new(Wire, id);
            _sub = Net.Peers.Subscribe(p => Peers = p);
        }
        public void Dispose() { _sub.Dispose(); Net.Dispose(); }
    }

    private static (Hub, Pc, Pc, Pc) Crew(out string code)
    {
        var hub = new Hub();
        Pc a = new(hub, A), b = new(hub, B), p = new(hub, P);
        hub.Pcs.Add(a.Wire);
        a.Net.OpenCode = code = PassengerCode.Make(A);
        return (hub, a, b, p);
    }

    [Fact]
    public void A_passenger_code_leads_to_the_pilot_without_showing_their_code()
    {
        for (var i = 0; i < 2000; i++)
        {
            var id = FsCopilot.Random.String(8);
            var code = PassengerCode.Make(id);
            Assert.Equal(PassengerCode.Length, code.Length);
            Assert.Equal(id, PassengerCode.Target(code));
            Assert.DoesNotContain(id, code);
        }
        Assert.Equal("AB12CD34", PassengerCode.Target(PassengerCode.Make("AB12CD34")));
        Assert.Null(PassengerCode.Target("PILOTAAA"));
        Assert.Null(PassengerCode.Target("abcdefghij"));
        Assert.Null(PassengerCode.Target(null));
        Assert.NotEqual(PassengerCode.Make(A, "QX"), PassengerCode.Make(A, "QY"));
    }

    [Fact]
    public async Task Everyone_knows_who_is_a_passenger()
    {
        var (_, a, b, p) = Crew(out var code);
        using (a) using (b) using (p)
        {
            await b.Net.Connect(A, default);
            Assert.Equal(ConnectionResult.Success, await p.Net.Connect(code, default));
            Assert.Equal(A, p.Wire.Asked);
            Assert.True(p.Net.IsPassenger);
            Assert.False(a.Net.IsPassenger || b.Net.IsPassenger);
            await Until(() => a.Peers.Count == 2 && a.Peers.All(x => x.Connected) && b.Peers.Count == 2 && b.Peers.All(x => x.Connected) && p.Peers.Count(x => x.Connected) == 2);
            Assert.Equal(P, Assert.Single(a.Peers, x => x.Passenger).PeerId);
            Assert.Equal(P, Assert.Single(b.Peers, x => x.Passenger).PeerId);
            Assert.DoesNotContain(p.Peers, x => x.Passenger);
            Assert.True(a.Net.IsPassengerPeer(P));
            Assert.False(a.Net.IsPassengerPeer(B));
        }
    }

    [Fact]
    public async Task Nothing_from_a_passenger_gets_out_but_requests()
    {
        var (_, a, b, p) = Crew(out var code);
        using (a) using (b) using (p)
        {
            var got = new List<object>();
            a.Net.Stream<object>().Subscribe(x => { if (x is not CrewRole) got.Add(x); });
            await p.Net.Connect(code, default);
            p.Net.SendAll(new CrewHello(P, "cpt", 1));
            p.Net.SendAll(new PositionClaim(P, "mine"));
            p.Net.SendAll(new PositionClaim(P, "mine"), Delivery.Bulk);
            Assert.Empty(got);
            p.Net.SendAll(new Coordinator.Update("L:BLIND", 1.0));   // filtered by the profile, in the Coordinator
            Assert.Single(got);

            // and the other way: everything but the radios and seat checks
            var seat = 0; var claims = 0;
            p.Net.Stream<CrewHello>().Subscribe(_ => seat++);
            p.Net.Stream<PositionClaim>().Subscribe(_ => claims++);
            a.Net.SendAll(new CrewHello(A, "cpt", 1));
            a.Net.SendAll(new PositionClaim(A, "pilot in control"));
            Assert.Equal((0, 1), (seat, claims));
        }
    }

    [Fact]
    public async Task The_intercom_stays_in_the_cockpit()
    {
        var (_, a, b, p) = Crew(out var code);
        using (a) using (b) using (p)
        {
            await b.Net.Connect(A, default);
            await p.Net.Connect(code, default);
            var (atA, atP) = (0, 0);
            a.Net.Stream<IntercomFrame>().Subscribe(_ => atA++);
            p.Net.Stream<IntercomFrame>().Subscribe(_ => atP++);
            p.Net.SendAll(new IntercomFrame(P, 0, []), unreliable: true);
            a.Net.SendAll(new IntercomFrame(A, 0, []), unreliable: true);
            Assert.Equal((0, 0), (atA, atP));
            // Only taking a break in the cabin: still one of the pilots.
            b.Net.Riding = true;
            b.Net.SendAll(new IntercomFrame(B, 0, []), unreliable: true);
            Assert.Equal((1, 0), (atA, atP));
        }
    }

    [Fact]
    public async Task An_old_code_sends_the_passenger_off()
    {
        var (_, a, b, p) = Crew(out var code);
        using (a) using (b) using (p)
        {
            var refused = 0;
            p.Net.Refused.Subscribe(_ => refused++);
            await p.Net.Connect(code, default);
            await Task.Delay(1500);
            Assert.Equal(0, refused);
            a.Net.OpenCode = PassengerCode.Make(A, "ZZ") is var other && other != code ? other : null;
            await Until(() => refused > 0);
            p.Net.Disconnect();
            Assert.False(p.Net.IsPassenger);
            Assert.True(a.Net.IsPassengerPeer(P));   // still known as one when "left" comes in
        }
    }

    [Fact]
    public async Task A_failed_join_leaves_a_pilot()
    {
        var hub = new Hub();
        using var p = new Pc(hub, P);
        Assert.Equal(ConnectionResult.Failed, await p.Net.Connect(PassengerCode.Make(A), default));
        Assert.False(p.Net.IsPassenger);
    }

    [Fact]
    public async Task A_silent_peer_counts_as_a_pilot_after_a_while()
    {
        var hub = new Hub();
        using var a = new Pc(hub, A);
        hub.Pcs.Add(a.Wire);
        var old = new Wire(hub, B);   // never says what it is
        await old.Connect(A, default);
        Assert.False(Assert.Single(a.Peers).Connected);
        await Until(() => a.Peers.Single().Connected);
        Assert.False(a.Peers.Single().Passenger);
    }

    [Fact]
    public void The_passenger_section_opens_lines_to_passengers()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "Definitions");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "pax-test-module.yaml"), "passenger:\n  - get: L:SEAT_LIGHT\n");
        File.WriteAllText(Path.Combine(dir, "pax-test.yaml"), """
            include:
              - pax-test-module.yaml
            shared:
              - get: L:BLIND_1
                set: (>L:BLIND_1_SET)
              - get: L:COCKPIT
            passenger:
              - get: L:Blind_1
              - get: L:TOILET
            """);
        var d = Definitions.Load("pax-test");
        Assert.Equal(4, d.Count);
        Assert.Equal(["L:BLIND_1", "L:SEAT_LIGHT", "L:TOILET"], d.Where(x => x.Passenger).Select(x => x.Get).Order());
        Assert.Equal("(>L:BLIND_1_SET)", d.Single(x => x.Get == "L:BLIND_1").SetText);
        Assert.All(d, x => Assert.True(x.Shared));
    }

    private static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 80 && !done(); i++) await Task.Delay(100);
        Assert.True(done());
    }
}

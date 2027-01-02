namespace FsCopilot.Tests;

using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Reactive.Linq;
using FsCopilot.Network;
using FsCopilot.Simulation;
using Xunit;

// Who gets in, over real connections on this PC: by address, and through a relay.
public class JoinTests
{
    private const string A = "AAAAAAAA", B = "BBBBBBBB", C = "CCCCCCCC", P = "PPPPPPPP", X = "XXXXXXXX";

    private record Word(string Text) { public class Codec : IPacketCodec<Word> {
        public void Encode(Word p, BinaryWriter bw) => bw.Write(p.Text); public Word Decode(BinaryReader br) => new(br.ReadString()); } }
    private record PaxWord(string Text) : IFromPassenger, IMarked { public bool ByPassenger { get; set; } public class Codec : IPacketCodec<PaxWord> {
        public void Encode(PaxWord p, BinaryWriter bw) => bw.Write(p.Text); public PaxWord Decode(BinaryReader br) => new(br.ReadString()); } }
    private record PilotWord(string Text) : INotForPassengers { public class Codec : IPacketCodec<PilotWord> {
        public void Encode(PilotWord p, BinaryWriter bw) => bw.Write(p.Text); public PilotWord Decode(BinaryReader br) => new(br.ReadString()); } }

    private sealed class Pc : IDisposable
    {
        public readonly INetwork Wire;
        public readonly CrewNetwork Net;
        public readonly SessionKeys Keys;
        public readonly List<string> Heard = [];
        public readonly List<string> Steps = [];
        public ICollection<Peer> Peers = [];
        public IReadOnlyList<JoinRequest> Asking = [];
        public int Waits, Left;
        public bool Ask;
        public readonly string Id;
        private readonly List<IDisposable> _d = [];

        public Pc(string id, bool relay = false, double askFor = 60, bool punched = false)
        {
            Id = id;
            Keys = new(id);
            Wire = punched ? new P2PNetwork("127.0.0.1", id, id.ToLowerInvariant(), false, true, Keys) : relay ? new HybridNetwork("127.0.0.1", id, id.ToLowerInvariant(), direct: false, keys: Keys) : new DirectNetwork(id, id.ToLowerInvariant(), 0, "127.0.0.1", Keys);
            Net = new(Wire, id, Keys, id.ToLowerInvariant(), () => Ask) { AskFor = TimeSpan.FromSeconds(askFor) };
            Net.RegisterPacket<Word, Word.Codec>();
            Net.RegisterPacket<PaxWord, PaxWord.Codec>();
            Net.RegisterPacket<PilotWord, PilotWord.Codec>();
            _d.Add(Net.Peers.Subscribe(p => Peers = p));
            _d.Add(Net.Requests.Subscribe(r => Asking = r));
            _d.Add(Net.Waiting.Subscribe(_ => Interlocked.Increment(ref Waits)));
            _d.Add(Net.PeerLeft.Subscribe(_ => Interlocked.Increment(ref Left)));
            Net.Entering += () => { lock (Steps) Steps.Add("entering"); };
            _d.Add(Wire.Stream<Word>().Subscribe(w => { lock (Heard) Heard.Add(w.Text); lock (Steps) Steps.Add(w.Text); }));
            _d.Add(Wire.Stream<PaxWord>().Subscribe(w => { lock (Heard) Heard.Add(w.Text + (w.ByPassenger ? " (passenger)" : "")); }));
            _d.Add(Wire.Stream<PilotWord>().Subscribe(w => { lock (Heard) Heard.Add(w.Text); }));
        }

        public string At => $"127.0.0.1:{((DirectNetwork)Wire).Port}";
        public Task<ConnectionResult> Join(Pc other, CancellationToken ct = default) => Net.Connect(Wire is DirectNetwork ? other.At : other.Id, ct);
        public string OnBoard => string.Join(' ', Peers.Where(p => p.Connected).Select(p => p.PeerId + (p.Passenger ? "*" : "")).Order());
        public int Count(string word) { lock (Heard) return Heard.Count(h => h == word); }
        public void Dispose() { foreach (var d in _d) d.Dispose(); Net.Dispose(); }
    }

    // ---- The keys ----

    [Fact]
    public void Only_who_has_the_keys_reads_and_only_pilots_write()
    {
        using SessionKeys host = new(A), pilot = new(B), passenger = new(P), stranger = new(X);
        void Let(SessionKeys who, string id, bool asPilot) { who.Expect(A); who.Take(host.Grant(id, who.PublicKey, asPilot)!); }
        Let(pilot, B, true);
        Let(passenger, P, false);
        byte[] body = [7, 1, 2, 3];

        var sealedOne = host.Seal(body, false);
        Assert.Equal(body.Length + SessionKeys.Overhead, sealedOne.Length);
        Assert.Equal(body, pilot.Unseal(sealedOne, out _, out var fromPax));
        Assert.False(fromPax);
        Assert.Equal(body, passenger.Unseal(sealedOne, out _, out _));
        Assert.Null(stranger.Unseal(sealedOne, out _, out _));
        Assert.Null(pilot.Unseal(sealedOne, out _, out _));             // the same one again

        var secret = host.Seal(body, true);
        Assert.Equal(body, pilot.Unseal(secret, out _, out _));
        Assert.Null(passenger.Unseal(secret, out _, out _));
        Assert.Empty(passenger.Seal(body, true));

        var pax = passenger.Seal(body, false);
        Assert.Equal(body, host.Unseal(pax, out _, out fromPax));
        Assert.True(fromPax);
        var posing = passenger.Seal(body, false);
        posing[0] = host.Seal(body, false)[0];                          // says it's from a pilot
        Assert.Null(pilot.Unseal([.. posing, .. new byte[16]], out _, out _));

        for (var i = 0; i < sealedOne.Length; i++)
        {
            var changed = host.Seal(body, false);
            changed[i] ^= 1;
            Assert.True(pilot.Unseal(changed, out var clear, out _) is null || clear);   // the first byte can only make it a clear one
        }

        host.Renew();
        Assert.Null(pilot.Unseal(host.Seal(body, false), out _, out _));
    }

    [Fact]
    public void Keys_are_taken_only_from_the_pilot_we_join()
    {
        using SessionKeys a = new(A), b = new(B), fake = new(A);
        var mine = b.Seal([1], false);
        b.Take(a.Grant(B, b.PublicKey, true)!);                         // nobody joined
        Assert.Null(a.Unseal(b.Seal([1], false), out _, out _));
        b.Expect(A);
        b.Take(a.Grant(C, b.PublicKey, true)!);                         // for somebody else
        Assert.Null(a.Unseal(b.Seal([1], false), out _, out _));
        b.Take(a.Grant(B, b.PublicKey, true)!);
        Assert.NotNull(a.Unseal(b.Seal([1], false), out _, out _));
        b.Take(fake.Grant(B, b.PublicKey, true)!);                      // another PC with the same ID
        Assert.NotNull(a.Unseal(b.Seal([1], false), out _, out _));
        Assert.Null(a.Grant(B, [1, 2, 3], true));
        Assert.NotEmpty(mine);
    }

    [Fact]
    public void Late_and_lost_messages_are_told_from_repeated_ones()
    {
        using SessionKeys a = new(A), b = new(B);
        b.Expect(A);
        b.Take(a.Grant(B, b.PublicKey, true)!);
        var all = Enumerable.Range(0, 40000).Select(_ => a.Seal([1], false)).ToArray();
        bool New(int i) => b.Unseal(all[i], out _, out _) is not null;
        Assert.True(New(5) && New(3) && New(4) && !New(3) && !New(5));
        Assert.True(New(16000) && New(15999) && New(6) && !New(6));
        Assert.True(New(39999) && !New(100) && New(39000) && !New(39000) && New(24000) && !New(39999));
    }

    // ---- On the way ----

    // Passes on everything for that port and writes it down.
    private sealed class Tap : IDisposable
    {
        private readonly UdpClient _in = new(new IPEndPoint(IPAddress.Loopback, 0)), _out = new(new IPEndPoint(IPAddress.Loopback, 0));
        private IPEndPoint? _from;
        private readonly ConcurrentQueue<string> _seen = new();
        public IPEndPoint At => (IPEndPoint)_in.Client.LocalEndPoint!;
        public bool Saw(string text) => _seen.Any(s => s.Contains(text));

        public Tap(int port)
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
                try { r = await socket.ReceiveAsync(); } catch (SocketException) { continue; } catch (ObjectDisposedException) { return; }
                _seen.Enqueue(System.Text.Encoding.Latin1.GetString(r.Buffer));
                var (via, to) = where(r);
                try { await via.SendAsync(r.Buffer, to); } catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
            }
        }

        public void Dispose() { _in.Dispose(); _out.Dispose(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Nobody_on_the_way_reads_a_direct_link(bool byCode)
    {
        using Pc a = new(A, punched: byCode), b = new(B, punched: byCode);
        using var tap = new Tap(byCode ? ((P2PNetwork)a.Wire).Port : ((DirectNetwork)a.Wire).Port);
        if (byCode)
        {
            ((P2PNetwork)b.Wire).Reach(tap.At, A);
            await Until(() => ((P2PNetwork)b.Wire).Reached().Contains(A) && ((P2PNetwork)a.Wire).Reached().Contains(B));
        }
        Assert.Equal(ConnectionResult.Success, await b.Net.Connect(byCode ? A : $"127.0.0.1:{tap.At.Port}", default));
        await Until(() => a.OnBoard == B && b.OnBoard == A);
        foreach (var delivery in Enum.GetValues<Delivery>())
        {
            a.Net.SendAll(new Word($"a secret word {delivery}"), delivery);
            b.Net.SendAll(new Word($"a secret word {delivery}"), delivery);
            await Until(() => a.Count($"a secret word {delivery}") == 1 && b.Count($"a secret word {delivery}") == 1);
        }
        Assert.True(tap.Saw(B));               // asking to join is in the clear, so it did go through here
        Assert.False(tap.Saw("a secret word"));
    }

    [Fact]
    public void Only_this_PC_means_IPv6_too()
    {
        using Pc a = new(A);
        var port = ((DirectNetwork)a.Wire).Port;
        var open = System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveUdpListeners().Where(l => l.Port == port).ToArray();
        Assert.NotEmpty(open);
        Assert.All(open, l => Assert.True(IPAddress.IsLoopback(l.Address), l.ToString()));
    }

    // ---- By address ----

    [Fact]
    public async Task Anyone_with_the_address_gets_in_and_everybody_finds_each_other()
    {
        using Pc a = new(A), b = new(B), c = new(C);
        Assert.Equal(ConnectionResult.Success, await b.Join(a));
        await Until(() => a.OnBoard == B && b.OnBoard == A);
        a.Net.SendAll(new Word("one"));
        await Until(() => b.Count("one") == 1);
        Assert.Equal(["entering", "one"], b.Steps);
        Assert.Empty(a.Steps);                                          // the host follows nobody
        Assert.Equal(ConnectionResult.Success, await c.Join(a));
        await Until(() => a.OnBoard == $"{B} {C}" && b.OnBoard == $"{A} {C}" && c.OnBoard == $"{A} {B}");
        c.Net.SendAll(new Word("two"));
        await Until(() => a.Count("two") == 1 && b.Count("two") == 1);
        Assert.Equal("cccccccc", b.Peers.Single(p => p.PeerId == C).Name);
    }

    [Fact]
    public async Task Linked_but_not_let_in_is_nowhere()
    {
        using Pc a = new(A), b = new(B), x = new(X);
        await b.Join(a);
        await Until(() => a.OnBoard == B);
        Assert.Equal(ConnectionResult.Success, await x.Wire.Connect(a.At, default));   // the link only
        await Task.Delay(1500);
        x.Wire.SendAll(new Word("let me fly"));
        x.Wire.SendAll(new CrewRole(X, ""));
        a.Net.SendAll(new Word("one"));
        await Until(() => b.Count("one") == 1);
        await Task.Delay(1500);
        Assert.Equal((B, 1, 0, 0), (a.OnBoard, a.Peers.Count, a.Heard.Count, x.Heard.Count));
        Assert.Equal(A, b.OnBoard);
        x.Wire.Disconnect();
        await Task.Delay(500);
        Assert.Equal(0, a.Left);
    }

    [Fact]
    public async Task Two_who_join_each_other_end_up_together()
    {
        using Pc a = new(A), b = new(B);
        a.Ask = b.Ask = true;
        var both = await Task.WhenAll(a.Join(b), b.Join(a)).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal([ConnectionResult.Success, ConnectionResult.Success], both);
        await Until(() => a.OnBoard == B && b.OnBoard == A);
        a.Net.SendAll(new Word("one"));
        b.Net.SendAll(new Word("two"));
        await Until(() => b.Count("one") == 1 && a.Count("two") == 1);
        // One of them decides who else gets in, never both or neither.
        var hosts = new bool[2];
        using var d = a.Net.Rule.Subscribe(r => hosts[0] = r.Host);
        using var e = b.Net.Rule.Subscribe(r => hosts[1] = r.Host);
        await Until(() => hosts[0] != hosts[1]);
        await Task.Delay(2500);
        Assert.NotEqual(hosts[0], hosts[1]);
    }

    [Fact]
    public async Task Who_leaves_hears_nothing_more_and_is_asked_about_again_by_the_next_host()
    {
        using Pc a = new(A), b = new(B);
        await b.Join(a);
        await Until(() => a.OnBoard == B);
        a.Net.Disconnect();
        await Until(() => b.OnBoard == "" && a.OnBoard == "");
        Assert.Equal(1, b.Left);
        a.Ask = true;
        var join = b.Join(a);
        await Until(() => a.Asking.Count == 1);
        a.Net.Answer(B, true);
        Assert.Equal(ConnectionResult.Success, await join);
        await Until(() => a.OnBoard == B && b.OnBoard == A);
        // dropped and back: the same PC isn't asked about twice
        b.Net.Disconnect();
        await Until(() => a.OnBoard == "");
        Assert.Equal(ConnectionResult.Success, await b.Join(a));
        Assert.Empty(a.Asking);
    }

    [Fact]
    public async Task Who_came_in_while_anyone_could_is_asked_about_after_the_switch()
    {
        using Pc a = new(A), b = new(B);
        await b.Join(a);
        await Until(() => a.OnBoard == B);
        a.Ask = true;
        await Task.Delay(1500);
        Assert.Equal(B, a.OnBoard);            // on board stays on board
        Assert.Empty(a.Asking);
        b.Net.Disconnect();
        await Task.Delay(1000);                // the old link has to close first
        var join = b.Join(a);                  // straight back
        await Until(() => a.Asking.Count == 1);
        a.Net.Answer(B, true);
        Assert.Equal(ConnectionResult.Success, await join);
        b.Net.Disconnect();
        await Task.Delay(1000);
        Assert.Equal(ConnectionResult.Success, await b.Join(a));
        Assert.Empty(a.Asking);
    }

    [Fact]
    public async Task Only_the_hosts_choice_counts()
    {
        using Pc a = new(A), b = new(B), c = new(C);
        (bool Host, bool Asks) rule = default;
        using var d = b.Net.Rule.Subscribe(r => rule = r);
        Assert.True(rule.Host);
        a.Ask = true;                          // the host wants to be asked, B's own setting says anyone
        var join = b.Join(a);
        await Until(() => a.Asking.Count == 1);
        a.Net.Answer(B, true);
        Assert.Equal(ConnectionResult.Success, await join);
        await Until(() => rule == (false, true));
        Assert.Equal(ConnectionResult.NotHost, await c.Join(b));
        Assert.Empty(b.Asking);
        Assert.Equal(B, a.OnBoard);

        a.Ask = false;                         // and the other way round
        b.Ask = true;
        await Until(() => rule == (false, false));
        Assert.Equal(ConnectionResult.Success, await c.Join(b));
        (bool Host, bool Asks) third = default;
        using var e = c.Net.Rule.Subscribe(r => third = r);
        await Until(() => a.OnBoard == $"{B} {C}" && third == (false, false));

        b.Net.Disconnect();                    // C came in through B, the host is still A
        await Until(() => c.OnBoard == A && rule.Host);
        await Task.Delay(1500);
        Assert.False(third.Host);
        a.Net.Disconnect();                    // the host left
        await Until(() => third.Host);
    }

    private record HostWord(string Text) : IFromHost { public class Codec : IPacketCodec<HostWord> {
        public void Encode(HostWord p, BinaryWriter bw) => bw.Write(p.Text); public HostWord Decode(BinaryReader br) => new(br.ReadString()); } }

    [Fact]
    public async Task A_pilot_takes_a_passenger_seat_and_comes_back()
    {
        using Pc a = new(A), b = new(B), c = new(C);
        var hosted = 0;
        foreach (var pc in new[] { a, b, c }) pc.Net.RegisterPacket<HostWord, HostWord.Codec>();
        b.Net.Stream<HostWord>().Subscribe(_ => hosted++);
        await b.Join(a);
        await Until(() => a.OnBoard == B && b.OnBoard == A);
        a.Net.Riding = true;
        await Until(() => b.OnBoard == A + "*");
        Assert.True(a.Net is { IsPassenger: true, IsGuest: false });
        a.Net.SendAll(new Word("fly"));
        a.Net.SendAll(new HostWord("the time"));
        await Until(() => hosted == 1);
        Assert.Equal(0, b.Count("fly"));
        // Still the one who lets others in.
        Assert.Equal(ConnectionResult.Success, await c.Join(a));
        await Until(() => c.OnBoard == $"{A}* {B}");
        a.Net.Riding = false;
        await Until(() => b.OnBoard == $"{A} {C}" && c.OnBoard == $"{A} {B}");
        a.Net.SendAll(new Word("fly again"));
        await Until(() => b.Count("fly again") == 1 && c.Count("fly again") == 1);
    }

    [Fact]
    public void Aircraft_with_a_flight_engineer()
    {
        foreach (var n in new[] { "DC-6", "FSS_Boeing_727_200F", "inibuilds-l1011", "microsoft_aircraft_b707", "TU154M_NATIVE" })
            Assert.True(FsCopilot.ViewModels.MainViewModel.HasFlightEngineer(n), n);
        foreach (var n in new[] { "A350", "FNX_32X", "777-300ER", "737-800", "douglas-dc3", "inibuilds-a340" })
            Assert.False(FsCopilot.ViewModels.MainViewModel.HasFlightEngineer(n), n);
    }

    // ---- By code, direct ----

    [Fact]
    public async Task The_direct_link_by_code_has_the_same_door()
    {
        using Pc a = new(A, punched: true), b = new(B, punched: true);
        a.Ask = true;
        ((P2PNetwork)b.Wire).Reach(new(System.Net.IPAddress.Loopback, ((P2PNetwork)a.Wire).Port), A);
        await Until(() => ((P2PNetwork)b.Wire).Reached().Contains(A) && ((P2PNetwork)a.Wire).Reached().Contains(B));
        b.Wire.SendAll(new Word("early"));
        await Task.Delay(1200);
        Assert.Equal(("", 0), (a.OnBoard, a.Heard.Count));
        var join = b.Join(a);
        await Until(() => a.Asking.Count == 1);
        a.Net.Answer(B, true);
        Assert.Equal(ConnectionResult.Success, await join);
        await Until(() => a.OnBoard == B && b.OnBoard == A && b.Peers.Single().Name == "aaaaaaaa");
        for (var i = 0; i < 200; i++) a.Net.SendAll(new Word("word" + i));
        await Until(() => b.Heard.Count(h => h.StartsWith("word")) == 200);
        Assert.Equal(Enumerable.Range(0, 200).Select(i => "word" + i), b.Heard.Where(h => h.StartsWith("word")));
    }

    // ---- Through the relay ----

    [Fact]
    public async Task The_relay_door()
    {
        using var relay = new PretendRelay();
        using Pc a = new(A, true), b = new(B, true), c = new(C, true), p = new(P, true), x = new(X, true);
        await Until(() => relay.Connected == 5);
        Assert.Equal(ConnectionResult.Success, await b.Join(a));
        await Until(() => a.OnBoard == B && b.OnBoard == A);

        // The ones on board go on while somebody waits, and when they're refused.
        a.Ask = true;
        var closed = relay.Closed;
        using var fast = Observable.Interval(TimeSpan.FromMilliseconds(20)).Subscribe(_ => a.Net.SendAll(new Word("tick"), unreliable: true));
        await Until(() => b.Count("tick") > 5);
        var join = c.Join(a);
        await Until(() => a.Asking.Count == 1 && c.Waits > 0);
        Assert.Equal(new JoinRequest(C, "cccccccc"), a.Asking[0]);
        var before = b.Count("tick");
        await Task.Delay(2000);
        Assert.InRange(b.Count("tick") - before, 50, 200);
        Assert.Equal((B, A, 0, false), (a.OnBoard, b.OnBoard, c.Heard.Count, join.IsCompleted));
        a.Net.Answer(C, false);
        Assert.Equal(ConnectionResult.Refused, await join);
        Assert.Empty(a.Asking);
        Assert.Empty(c.Steps);
        await Task.Delay(500);
        Assert.Equal((B, A, 0), (a.OnBoard, b.OnBoard, a.Left));
        Assert.Equal(1, relay.Closed - closed);                         // the one who was refused, by themselves

        // A passenger with the code isn't asked about. With an old code they stay out.
        Assert.Equal(ConnectionResult.Refused, await p.Net.Connect(PassengerCode.Make(A), default));
        Assert.False(p.Net.IsPassenger);
        a.Net.OpenCode = PassengerCode.Make(A);
        Assert.Equal(ConnectionResult.Success, await p.Net.Connect(a.Net.OpenCode, default));
        Assert.Empty(a.Asking);
        await Until(() => a.OnBoard == $"{B} {P}*" && b.OnBoard == $"{A} {P}*" && p.OnBoard == $"{A} {B}");

        // Their own app doesn't send these. One that did would get nowhere.
        fast.Dispose();
        p.Wire.SendAll(new Word("mine now"));
        p.Wire.SendAll(new PilotWord("hello"));
        p.Wire.SendAll(new CrewRole(B, ""));
        p.Wire.SendAll(new CrewRole(P, ""));
        p.Wire.SendAll(new PaxWord("please"));
        b.Wire.SendAll(new PilotWord("pilots"));
        await Until(() => a.Count("please (passenger)") == 1 && b.Count("please (passenger)") == 1 && a.Count("pilots") == 1);
        await Task.Delay(1500);
        Assert.Equal((0, 0, 0, 0), (a.Count("mine now"), b.Count("mine now"), a.Count("hello"), p.Count("pilots")));
        Assert.Equal($"{B} {P}*", a.OnBoard);
        Assert.Equal($"{A} {P}*", b.OnBoard);

        // Accepted: everybody finds everybody.
        join = x.Join(a);
        await Until(() => a.Asking.Count == 1);
        a.Net.Answer(X, true);
        Assert.Equal(ConnectionResult.Success, await join);
        await Until(() => x.OnBoard == $"{A} {B} {P}*" && b.OnBoard == $"{A} {P}* {X}" && p.OnBoard == $"{A} {B} {X}");

        // The relay never saw a word of it.
        b.Net.SendAll(new Word("a secret word"));
        await Until(() => a.Count("a secret word") == 1 && p.Count("a secret word") == 1);
        lock (relay.Passed) Assert.DoesNotContain(relay.Passed, m => System.Text.Encoding.ASCII.GetString(m).Contains("a secret word"));

        // A new passenger code sends the passenger off.
        var refused = 0;
        p.Net.Refused.Subscribe(_ => refused++);
        a.Net.OpenCode = null;
        await Until(() => refused > 0);
    }

    [Fact]
    public async Task Nobody_answers_or_the_pilot_gives_up()
    {
        using Pc a = new(A, askFor: 3), b = new(B), c = new(C);
        a.Ask = true;
        var join = b.Join(a);
        using var stop = new CancellationTokenSource();
        var other = c.Join(a, stop.Token);
        await Until(() => a.Asking.Count == 2);
        stop.Cancel();
        Assert.Equal(ConnectionResult.Failed, await other);
        Assert.Equal(ConnectionResult.NoAnswer, await join);
        await Until(() => a.Asking.Count == 0);
        Assert.Equal("", a.OnBoard);
        // The option changed while someone waits: in at their next hello.
        await Task.Delay(5500);
        join = b.Join(a);
        await Until(() => a.Asking.Count == 1);
        a.Ask = false;
        Assert.Equal(ConnectionResult.Success, await join);
        await Until(() => a.Asking.Count == 0);
    }

    [Fact]
    public void Only_lines_open_to_passengers_are_taken_from_them()
    {
        Definition[] lines = [new(true, "L:SEAT_LIGHT", "", "") { Passenger = true }, new(true, "L:GEAR", "", "")];
        Assert.True(Coordinator.OpenToPassengers(lines, "l:seat_light"));
        Assert.False(Coordinator.OpenToPassengers(lines, "L:GEAR"));
        Assert.False(Coordinator.OpenToPassengers(lines, "L:OTHER"));
    }

    [Fact]
    public void A_name_is_cut_and_cleaned_for_the_question()
    {
        Assert.Equal("Ann", CrewNetwork.Clean(" A\nn\u202en "));
        Assert.Equal(25, CrewNetwork.Clean(new string('x', 400)).Length);
    }

    private static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 150 && !done(); i++) await Task.Delay(100);
        Assert.True(done());
    }
}

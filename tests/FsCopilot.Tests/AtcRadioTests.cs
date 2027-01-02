using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Runtime.CompilerServices;
using FsCopilot.Audio;
using FsCopilot.Network;
using FsCopilot.Simulation;

/// <summary>One ATC app, four people, one radio. No sound device, no keyboard.</summary>
public class AtcRadioTests
{
    private sealed class Air
    {
        public long Now = 1000;
        public string? Host = "host";
        public readonly HashSet<string> MayNot = [];
        public readonly List<Net> All = [];
        public readonly List<(string From, object What)> Sent = [];
        public readonly Queue<(Net To, object What)> OnTheWay = new();
        public void Arrive() { while (OnTheWay.TryDequeue(out var p)) p.To.In.OnNext(p.What); }
        public void Seat()
        {
            foreach (var n in All)
                n.Who.OnNext(All.Where(o => o != n).Select(o => (Peer)RuntimeHelpers.GetUninitializedObject(typeof(Peer)) with { PeerId = o.Id, Name = o.Id, Connected = true }).ToArray());
            Arrive();
        }
    }

    private sealed class Net(Air air, string id) : INetwork
    {
        public readonly Subject<object> In = new();
        public readonly BehaviorSubject<ICollection<Peer>> Who = new(Array.Empty<Peer>());
        public string Id => id;
        public IObservable<ICollection<Peer>> Peers => Who;
        public IObservable<bool> Connecting => Observable.Return(false);
        public IObservable<string> PeerLeft => Observable.Never<string>();
        public Task<ConnectionResult> Connect(string target, CancellationToken ct) => throw new NotSupportedException();
        public void Disconnect() { }
        public void DrainDisconnect(TimeSpan grace) { }
        public void SendAll<TPacket>(TPacket packet, bool unreliable = false) where TPacket : notnull
        {
            air.Sent.Add((id, packet));
            foreach (var n in air.All) if (n != this) air.OnTheWay.Enqueue((n, packet));
        }
        public void SendAll<TPacket>(TPacket packet, Delivery delivery) where TPacket : notnull => SendAll(packet);
        public void RegisterPacket<TPacket, TCodec>() where TPacket : notnull where TCodec : IPacketCodec<TPacket>, new() { }
        public IObservable<TPacket> Stream<TPacket>() => In.OfType<TPacket>();
        public void ResetPacketLoss() { }
    }

    private sealed class Person
    {
        public readonly AtcRadio Radio;
        public readonly Net Net;
        public readonly List<byte> Hears = [];
        public Person(Air air, string id)
        {
            Net = new(air, id);
            Radio = new(Net, id, () => air.Host, p => !air.MayNot.Contains(p), () => air.Now);
            Radio.Heard += (f, _) => Hears.Add(f.Opus[0]);
            air.All.Add(Net);
        }
    }

    private static (Air Air, Person Host, Person Fo, Person Radio, Person Nav) Four(bool open = true)
    {
        var air = new Air();
        Person host = new(air, "host"), fo = new(air, "fo"), radio = new(air, "radio"), nav = new(air, "nav");
        host.Radio.Open = open;
        air.Seat();
        return (air, host, fo, radio, nav);
    }

    // 20 ms: everybody who holds their key says their number; the ATC app gets what comes out.
    private static List<byte> Run(Air air, Person host, int frames, params (Person Who, byte Says)[] talk)
    {
        var atc = new List<byte>();
        for (var i = 0; i < frames; i++)
        {
            foreach (var (who, says) in talk)
                if (who == host) { if (who.Radio.Own(true)) { atc.Add(says); who.Radio.Share([says]); } }
                else if (who.Radio.Press(true)) who.Radio.Speak([says]);
            air.Arrive();
            host.Radio.Tick();
            if (host.Radio.Next().Opus is { } opus) atc.Add(opus[0]);
            air.Arrive();
            air.Now += 20;
        }
        return atc;
    }

    [Fact]
    public void TheRadioOperatorCallsAndEverybodyHearsIt()
    {
        var (air, host, fo, radio, nav) = Four();
        var atc = Run(air, host, 20, (radio, 7));
        Assert.True(host.Radio.KeyDown);
        Assert.All(new[] { host, fo, radio, nav }, p => Assert.Equal("radio", p.Radio.OnAir));
        radio.Radio.Press(false);
        atc.AddRange(Run(air, host, 20));
        Assert.Equal(20, atc.Count); Assert.All(atc, b => Assert.Equal(7, b));      // to the last syllable
        Assert.False(host.Radio.KeyDown);
        Assert.Null(nav.Radio.OnAir);
        Assert.Equal(20, fo.Hears.Count); Assert.Equal(20, nav.Hears.Count); Assert.Equal(20, host.Hears.Count); Assert.Empty(radio.Hears);
    }

    [Fact]
    public void TwoAtOnceAreNeverMixed()
    {
        var (air, host, fo, radio, nav) = Four();
        var atc = Run(air, host, 30, (radio, 7), (fo, 3));
        Assert.All(atc, b => Assert.Equal(7, b)); Assert.InRange(atc.Count, 25, 30);
        Assert.Equal(AtcRadio.Answer.Busy, fo.Radio.State); Assert.Equal(AtcRadio.Answer.Talking, radio.Radio.State);
        Assert.DoesNotContain((byte)3, nav.Hears);
        // The radio operator is done, the first officer still holds the key: half a sentence isn't for ATC.
        radio.Radio.Press(false); air.Arrive();
        Assert.DoesNotContain((byte)3, Run(air, host, 30, (fo, 3)));
        fo.Radio.Press(false); air.Arrive();
        Assert.Contains((byte)3, Run(air, host, 30, (fo, 3)));
        Assert.Equal("fo", nav.Radio.OnAir);
    }

    [Fact]
    public void ThePilotAtTheAtcAppSharesTheRadioLikeEverybodyElse()
    {
        var (air, host, fo, radio, nav) = Four();
        var atc = Run(air, host, 10, (host, 1));
        Assert.Equal(10, atc.Count); Assert.False(host.Radio.KeyDown);      // they hold the real key themselves
        Assert.Equal(10, nav.Hears.Count);
        Assert.DoesNotContain((byte)3, Run(air, host, 10, (host, 1), (fo, 3)));
        Assert.Equal(AtcRadio.Answer.Busy, fo.Radio.State);
        host.Radio.Own(false); fo.Radio.Press(false); air.Arrive();
        Run(air, host, 10, (radio, 7));
        Assert.DoesNotContain((byte)1, Run(air, host, 10, (radio, 7), (host, 1)));
        Assert.Equal(AtcRadio.Answer.Busy, host.Radio.State);
    }

    [Fact]
    public void WhoIsntTickedHearsButDoesntTalk()
    {
        var (air, host, fo, radio, nav) = Four();
        air.MayNot.Add("nav");
        Assert.Empty(Run(air, host, 20, (nav, 9)));
        Assert.Equal(AtcRadio.Answer.NotYours, nav.Radio.State);
        Assert.DoesNotContain(air.Sent, s => s.From == "nav");
        // Neither from an app that doesn't ask: the PC with the ATC app refuses it too.
        for (uint i = 0; i < 20; i++) { nav.Net.SendAll(new VoicePtt("nav", true)); nav.Net.SendAll(new VoiceFrame("nav", i, [9])); air.Arrive(); Assert.Null(host.Radio.Next().Opus); }
        Assert.Null(host.Radio.OnAir);
        Run(air, host, 10, (fo, 3));
        Assert.Equal(10, nav.Hears.Count);
    }

    [Fact]
    public void WhoVanishesInTheMiddleOfACallLetsGo()
    {
        var (air, host, fo, radio, nav) = Four();
        Run(air, host, 10, (radio, 7));
        Run(air, host, 70); Assert.True(host.Radio.KeyDown);       // 1.4 s: maybe a bad line
        Run(air, host, 10); Assert.False(host.Radio.KeyDown);
        Assert.Contains((byte)3, Run(air, host, 10, (fo, 3)));
    }

    [Fact]
    public void AStuckKeyGivesTheRadioBackAfterAMinute()
    {
        var (air, host, fo, radio, _) = Four();
        Run(air, host, 2990, (radio, 7)); Assert.True(host.Radio.KeyDown);
        Run(air, host, 30, (radio, 7)); Assert.False(host.Radio.KeyDown);
        Assert.Contains((byte)3, Run(air, host, 20, (radio, 7), (fo, 3)));
    }

    [Fact]
    public void LostAndDelayedVoiceDoesntCutACall()
    {
        var (air, host, _, radio, _) = Four();
        // The voice is there before the word that they pressed, the third is lost, and two change places.
        void In(object p) => host.Net.In.OnNext(p);
        foreach (uint i in new uint[] { 0, 1, 3, 5, 4, 6 }) In(new VoiceFrame("radio", i, [(byte)(10 + i)]));
        In(new VoicePtt("radio", true));
        In(new VoicePtt("radio", false));
        In(new VoiceFrame("radio", 7, [17]));
        var atc = new List<int>();
        for (var i = 0; i < 12; i++) { var (o, lost) = host.Radio.Next(); if (o != null || lost) atc.Add(o?[0] ?? 0); host.Radio.Tick(); air.Now += 20; }
        Assert.Equal([10, 11, 0, 13, 14, 15, 16, 17], atc);
        // One that comes after everything is no new call.
        In(new VoiceFrame("radio", 8, [18]));
        Assert.Null(host.Radio.OnAir);
    }

    [Fact]
    public void TheOthersKnowWhenThatPcTakesNoVoices()
    {
        var (air, host, fo, _, _) = Four(open: false);
        Assert.Empty(Run(air, host, 5, (fo, 3)));
        Assert.Equal(AtcRadio.Answer.Closed, fo.Radio.State);
        fo.Radio.Press(false);
        host.Radio.Open = true; air.Arrive();
        Assert.NotEmpty(Run(air, host, 10, (fo, 3)));
    }

    [Fact]
    public void AnotherPersonsAtcAppStartsWithAFreeRadio()
    {
        var (air, host, fo, radio, nav) = Four();
        Run(air, host, 10, (radio, 7));
        air.Host = "nav"; host.Radio.Open = false; nav.Radio.Open = true; air.Arrive();
        Assert.Null(fo.Radio.OnAir);
        Assert.NotEmpty(Run(air, nav, 10, (fo, 3)));
        Assert.Equal("fo", host.Radio.OnAir);
    }

    [Fact]
    public void PressedAtTheSameMomentEndsWithOne()
    {
        var (air, host, fo, radio, nav) = Four();
        fo.Radio.Press(true); radio.Radio.Press(true);       // neither has heard of the other
        fo.Radio.Speak([3]); radio.Radio.Speak([7]);
        var atc = Run(air, host, 20, (radio, 7), (fo, 3));
        Assert.Single(atc.Distinct());
        Assert.Single(new[] { fo, radio }, p => p.Radio.State == AtcRadio.Answer.Talking);
        Assert.Single(nav.Hears.Distinct());
    }

    [Fact]
    public void TheRadioOperatorTalksToAtcAndTheEngineerDoesnt()
    {
        Assert.True(CrewAccess.Usual.Of(CrewRole.Radio).HasFlag(CrewArea.Atc));
        Assert.True(CrewAccess.Usual.Of(CrewRole.Pilot).HasFlag(CrewArea.Atc));
        Assert.False(CrewAccess.Usual.Of(CrewRole.Engineer).HasFlag(CrewArea.Atc));
        Assert.False(CrewAccess.Usual.Of(CrewRole.Navigator).HasFlag(CrewArea.Atc));
        Assert.Equal(CrewArea.All, CrewAreas.Listed.Aggregate(CrewArea.None, (a, l) => a | l.Area));
    }
}

using Settings = FsCopilot.Settings;
using System.Collections.Concurrent;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Reflection;
using System.Runtime.CompilerServices;
using FsCopilot.Audio;
using FsCopilot.Connection;
using FsCopilot.Network;

/// <summary>The crew's voices without a microphone, headphones or network.</summary>
public class IntercomTests
{
    private const int Frame = IntercomLine.Frame, Rate = IntercomLine.Rate;

    private static float[] Tone(double hz, int frame, float loud = 0.3f) =>
        Enumerable.Range(0, Frame).Select(i => loud * (float)Math.Sin(2 * Math.PI * hz * (frame * Frame + i) / Rate)).ToArray();

    // How much of this tone is in there (0…1, as loud as it was made).
    private static double Has(double hz, IReadOnlyList<float> s)
    {
        double a = 0, b = 0;
        for (var i = 0; i < s.Count; i++) { a += s[i] * Math.Sin(2 * Math.PI * hz * i / Rate); b += s[i] * Math.Cos(2 * Math.PI * hz * i / Rate); }
        return 2 * Math.Sqrt(a * a + b * b) / s.Count;
    }

    private static List<float> Play(IntercomLine line, int frames)
    {
        var heard = new List<float>();
        var buf = new float[Frame];
        for (var i = 0; i < frames; i++) { line.Mix(buf); heard.AddRange(buf); }
        return heard;
    }

    [Fact]
    public void TwoWhoTalkAtOnceAreBothHeard()
    {
        IntercomLine a = new(), b = new(), ear = new();
        for (var i = 0; i < 12; i++) { ear.Hear(a.Speak("a", Tone(400, i))!); ear.Hear(b.Speak("b", Tone(1000, i))!); }
        Assert.Equal(["a", "b"], ear.Talking);
        var heard = Play(ear, 12).Skip(Frame * 4).Take(Frame * 6).ToList();
        Assert.InRange(Has(400, heard), 0.15, 0.45);
        Assert.InRange(Has(1000, heard), 0.15, 0.45);
        Assert.InRange(Has(2300, heard), 0, 0.03);
    }

    [Fact]
    public void LostLateAndDoubleFramesDontStopAVoice()
    {
        IntercomLine a = new(), ear = new();
        var sent = Enumerable.Range(0, 14).Select(i => a.Speak("a", Tone(400, i))!).ToList();
        foreach (var i in new[] { 1, 0, 2, 2, 4, 3, 6, 7, 8, 10, 9, 11, 12, 13 }) ear.Hear(sent[i]);      // 5 is lost
        var heard = Play(ear, 14);
        Assert.InRange(Has(400, heard.Skip(Frame * 7).Take(Frame * 6).ToList()), 0.15, 0.45);
        ear.Hear(sent[3]);      // long over
        Assert.DoesNotContain(Play(ear, 3), s => Math.Abs(s) > 0.05);
    }

    [Fact]
    public void AVeryShortWordIsHeardToo()
    {
        var now = DateTime.UtcNow;
        IntercomLine a = new(), ear = new(() => now);
        ear.Hear(a.Speak("a", Tone(400, 0))!);
        var buf = new float[Frame];
        Assert.False(ear.Mix(buf));
        now += TimeSpan.FromMilliseconds(150);
        Assert.True(ear.Mix(buf));
        Assert.False(ear.Mix(buf));
    }

    [Fact]
    public void WhoStartsTheAppAgainIsHeardAtOnce()
    {
        IntercomLine before = new(), after = new(), ear = new();
        for (var i = 0; i < 2000; i++) { var f = before.Speak("a", Tone(400, i))!; ear.Hear(f); ear.Mix(new float[Frame]); }
        for (var i = 0; i < 8; i++) ear.Hear(after.Speak("a", Tone(1000, i))!);
        Assert.InRange(Has(1000, Play(ear, 8).Skip(Frame * 3).Take(Frame * 4).ToList()), 0.15, 0.45);
    }

    [Fact]
    public void AVoiceNeverFallsFarBehind()
    {
        IntercomLine a = new(), ear = new();
        for (var i = 0; i < 200; i++) ear.Hear(a.Speak("a", Tone(400, i))!);
        var n = 0;
        while (ear.Mix(new float[Frame])) n++;
        Assert.InRange(n, 1, 15);
    }

    [Fact]
    public void WhatIsNoVoiceIsIgnored()
    {
        var ear = new IntercomLine();
        for (uint i = 0; i < 6; i++) ear.Hear(new("x", i, [.. Enumerable.Repeat((byte)0xFF, 40)]));
        for (uint i = 6; i < 9; i++) ear.Hear(new("x", i, []));
        Assert.All(Play(ear, 10), s => Assert.InRange(s, -1f, 1f));
    }

    [Fact]
    public void LoudVoicesTogetherStayInRange()
    {
        IntercomLine ear = new();
        for (var p = 0; p < 5; p++) { var l = new IntercomLine(); for (var i = 0; i < 10; i++) ear.Hear(l.Speak($"p{p}", Tone(400, i, 0.9f))!); }
        Assert.All(Play(ear, 10), s => Assert.InRange(s, -1f, 1f));
    }

    [Fact]
    public void TheOpenMicrophoneKeepsTheFirstSyllableAndClosesAfterTheLast()
    {
        var gate = new VoiceGate();
        for (var i = 0; i < 10; i++) Assert.Empty(gate.Pass(Tone(400, i, 0.001f), -42));
        Assert.Equal(4, gate.Pass(Tone(400, 10), -42).Count);
        Assert.Single(gate.Pass(Tone(400, 11), -42));
        var tail = 0;
        while (gate.Pass(Tone(400, 12, 0.001f), -42).Count > 0) tail++;
        Assert.InRange(tail, 15, 30);      // about half a second
    }

    [Fact]
    public void ATooLongFrameIsRefused()
    {
        using var m = new MemoryStream();
        new IntercomFrame.Codec().Encode(new("a", 7, new byte[AtcFrame.MaxOpusBytes + 1]), new BinaryWriter(m));
        m.Position = 0;
        Assert.Throws<InvalidDataException>(() => new IntercomFrame.Codec().Decode(new BinaryReader(m)));
        m.SetLength(0);
        new IntercomFrame.Codec().Encode(new("a", 7, [1, 2, 3]), new BinaryWriter(m));
        m.Position = 0;
        var back = new IntercomFrame.Codec().Decode(new BinaryReader(m));
        Assert.Equal(("a", 7u), (back.From, back.Seq)); Assert.Equal([1, 2, 3], back.Opus);
    }

    // ---- the whole thing, three people -----------------------------------------------------

    private sealed class Table
    {
        public readonly List<(string Id, Subject<object> In, BehaviorSubject<ICollection<Peer>> Peers)> All = [];
        public readonly List<(string From, object Packet)> Sent = [];
        public void Seat()
        {
            foreach (var x in All)
                x.Peers.OnNext(All.Where(o => o.Id != x.Id).Select(o => (Peer)RuntimeHelpers.GetUninitializedObject(typeof(Peer)) with { PeerId = o.Id, Name = o.Id.ToUpperInvariant(), Connected = true }).ToArray());
        }
    }

    private sealed class Net(Table table, string id) : INetwork
    {
        private readonly Subject<object> _in = new();
        private readonly BehaviorSubject<ICollection<Peer>> _peers = new(Array.Empty<Peer>());
        public void Sit() { table.All.Add((id, _in, _peers)); table.Seat(); }
        public void Leave() { table.All.RemoveAll(x => x.Id == id); _peers.OnNext(Array.Empty<Peer>()); table.Seat(); }
        public IObservable<ICollection<Peer>> Peers => _peers;
        public IObservable<bool> Connecting => Observable.Return(false);
        public IObservable<string> PeerLeft => Observable.Never<string>();
        public Task<ConnectionResult> Connect(string target, CancellationToken ct) => throw new NotSupportedException();
        public void Disconnect() { }
        public void DrainDisconnect(TimeSpan grace) { }
        public void SendAll<TPacket>(TPacket packet, bool unreliable = false) where TPacket : notnull
        {
            table.Sent.Add((id, packet));
            foreach (var x in table.All.ToArray()) if (x.Id != id) x.In.OnNext(packet);
        }
        public void SendAll<TPacket>(TPacket packet, Delivery delivery) where TPacket : notnull => SendAll(packet);
        public void RegisterPacket<TPacket, TCodec>() where TPacket : notnull where TCodec : IPacketCodec<TPacket>, new() { }
        public IObservable<TPacket> Stream<TPacket>() => _in.OfType<TPacket>();
        public void ResetPacketLoss() { }
    }

    private sealed class Sound : IIntercomSound
    {
        public bool IsOpen, NoDevice, Other;
        public int Opened;
        public readonly Queue<float[]> Mic = new();
        public readonly List<float> Heard = [];
        private int _wants;
        public string? Mic1, Out1, Was1, Was2;
        public readonly Queue<float[]> Speaker = new();
        public int ReadPlayed(float[] into) { if (!Speaker.TryDequeue(out var f)) return 0; f.CopyTo(into, 0); return f.Length; }
        public void Open(string? mic, string? output) { (Was1, Was2) = (Mic1, Out1) = (mic, output); if (NoDevice) throw new InvalidOperationException("no device"); IsOpen = true; Opened++; Other = false; }
        public void Close() => IsOpen = false;
        public bool Moved(string? mic, string? output) => Other || mic != Was1 || output != Was2;
        public int Read(float[] into) { _wants = 1; if (!Mic.TryDequeue(out var f)) return 0; f.CopyTo(into, 0); return f.Length; }
        public bool Hungry => _wants > 0;
        public void Play(float[] frame) { _wants--; Heard.AddRange(frame); }
    }

    private sealed class Person
    {
        public readonly Settings Settings = new();
        public readonly Sound Sound = new();
        public readonly Net Net;
        public readonly Intercom Intercom;
        public readonly HashSet<string> Held = [];
        public Person(Table table, string id, IntercomMode mode = IntercomMode.Open, string? key = null)
        {
            // Never written to the disk: whoever runs the tests keeps their own.
            typeof(Settings).GetField("_pending", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(Settings, new Timer(_ => { }));
            Settings.Intercom = mode; Settings.IntercomPtt = key;
            Net = new(table, id);
            Intercom = new(Net, Settings, id, Sound, p => Held.Contains(p.ToString()));
            Net.Sit();
        }
        public void Say(double hz, int frames) { for (var i = 0; i < frames; i++) Sound.Mic.Enqueue(Tone(hz, i)); }
    }

    private static void Run(int ticks, params Person[] all) { for (var i = 0; i < ticks; i++) foreach (var p in all) p.Intercom.Tick(); }
    private static double Hears(Person p, double hz) => p.Sound.Heard.Count < Frame ? 0 : p.Sound.Heard.Chunk(Frame * 5).Max(c => Has(hz, c));

    [Fact]
    public void EverybodyHearsTheOthersAndNobodyThemselves()
    {
        var t = new Table();
        Person a = new(t, "a"), b = new(t, "b"), c = new(t, "c");
        Run(2, a, b, c);
        a.Say(400, 30); b.Say(1000, 30);
        Run(40, a, b, c);
        Assert.True(Hears(c, 400) > 0.15 && Hears(c, 1000) > 0.15);
        Assert.True(Hears(a, 1000) > 0.15 && Hears(a, 400) < 0.03);
        Assert.True(Hears(b, 400) > 0.15 && Hears(b, 1000) < 0.03);
        Assert.Equal([("A", true), ("B", true)], c.Intercom.Crew);
    }

    [Fact]
    public void TheChosenDevicesAreOpenedAndAnotherChoiceCountsAtOnce()
    {
        var t = new Table();
        Person a = new(t, "a"), b = new(t, "b");
        a.Intercom.Mic = "headset";
        Run(3, a, b);
        Assert.Equal(("headset", null), (a.Sound.Mic1, a.Sound.Out1));
        Assert.Equal((null, null), (b.Sound.Mic1, b.Sound.Out1));
        a.Intercom.Output = "speakers"; Run(3, a, b);
        Assert.Equal(("headset", "speakers"), (a.Sound.Mic1, a.Sound.Out1));
        Assert.Equal(2, a.Sound.Opened); Assert.Equal(1, b.Sound.Opened);
    }

    [Fact]
    public void AChosenDeviceThatIsGoneStaysInTheListAndSaysSo()
    {
        (string, string)[] there = [("1", "Headset"), ("2", "Webcam")];
        Assert.Equal([null, "1", "2"], FsCopilot.Views.IntercomPanel.Choices(there, "2").Select(c => c.Id));
        var gone = FsCopilot.Views.IntercomPanel.Choices(there, "3");
        Assert.Equal("3", gone[^1].Id); Assert.Contains("isn't connected", gone[^1].Name);
    }

    [Theory]
    [InlineData(true)] [InlineData(false)]
    public void WhatTheLoudspeakersPlayDoesntGoBackToTheOthers(bool noEcho)
    {
        var t = new Table();
        Person a = new(t, "a"), b = new(t, "b");
        a.Intercom.NoEcho = noEcho;
        Run(2, a, b);
        // 6 s of something loud out of a's loudspeakers, 60 ms later in a's microphone.
        var random = new Random(3);
        var played = Enumerable.Range(0, 300).Select(_ => Enumerable.Range(0, Frame).Select(_ => (float)(random.NextDouble() - 0.5) * 0.5f).ToArray()).ToArray();
        for (var i = 0; i < played.Length; i++)
        {
            a.Sound.Speaker.Enqueue(played[i]);
            a.Sound.Mic.Enqueue(i < 3 ? new float[Frame] : played[i - 3].Select(x => x * 0.5f).ToArray());
            Run(1, a, b);
        }
        var late = b.Sound.Heard.Skip(200 * Frame).Take(80 * Frame).ToArray();
        var loud = Math.Sqrt(late.Sum(x => (double)x * x) / Math.Max(1, late.Length));
        Assert.True(noEcho ? loud < 0.005 : loud > 0.03, $"{loud:0.0000}");
    }

    [Fact]
    public void WhoHasItOffNeitherHearsNorSendsAndTheirMicrophoneStaysClosed()
    {
        var t = new Table();
        Person a = new(t, "a"), b = new(t, "b"), off = new(t, "off", IntercomMode.Off);
        off.Say(400, 30); a.Say(1000, 30);
        Run(40, a, b, off);
        Assert.Equal(0, off.Sound.Opened);
        Assert.Empty(off.Sound.Heard);
        Assert.DoesNotContain(t.Sent, s => s.From == "off");
        Assert.Equal(["B"], a.Intercom.Crew.Select(c => c.Name));
        // Switched on later, and off again.
        off.Intercom.Mode = IntercomMode.Open; Run(3, a, b, off);
        Assert.True(off.Sound.IsOpen);
        Assert.Equal(2, a.Intercom.Crew.Count); Assert.Equal(2, off.Intercom.Crew.Count);
        off.Intercom.Mode = IntercomMode.Off; Run(3, a, b, off);
        Assert.False(off.Sound.IsOpen);
        Assert.Single(a.Intercom.Crew);
    }

    [Fact]
    public void TheMicrophoneIsClosedWhileNobodyElseIsThere()
    {
        var t = new Table();
        var a = new Person(t, "a");
        Run(5, a);
        Assert.Equal(0, a.Sound.Opened);
        var b = new Person(t, "b");
        Run(3, a, b);
        Assert.True(a.Sound.IsOpen);
        b.Net.Leave(); Run(3, a);
        Assert.False(a.Sound.IsOpen);
        Assert.Contains("Nobody else", a.Intercom.Status);
    }

    [Fact]
    public void PushToTalkSendsOnlyWhileHeldAndNeverWithAtcs()
    {
        var t = new Table();
        Person a = new(t, "a", IntercomMode.PushToTalk, "key:112"), b = new(t, "b");
        int Frames() => t.Sent.Count(s => s is { From: "a", Packet: IntercomFrame });
        a.Say(400, 10); Run(15, a, b); Assert.Equal(0, Frames());
        a.Held.Add("key:112"); a.Say(400, 10); Run(15, a, b); Assert.Equal(10, Frames());
        // ATC's push-to-talk (Left Ctrl) too: nothing of it on the intercom.
        a.Held.Add("key:162"); a.Say(400, 10); Run(15, a, b); Assert.Equal(10, Frames());
        b.Held.Add("key:162"); b.Say(400, 10); Run(15, a, b);
        Assert.DoesNotContain(t.Sent, s => s is { From: "b", Packet: IntercomFrame });
    }

    [Fact]
    public void AtcsKeyIsRefused()
    {
        var a = new Person(new Table(), "a", IntercomMode.PushToTalk);
        Assert.Contains("Choose", a.Intercom.Status);
        Assert.False(a.Intercom.SetKey(new(0xA2, -1, 0)));
        a.Settings.AtcMyPtt = "joy:0:3";
        Assert.False(a.Intercom.SetKey(new(0, 0, 3)));
        Assert.False(a.Intercom.SetKey(new(0xA2, -1, 0)));      // the ATC app's own
        Assert.True(a.Intercom.SetKey(new(0, 0, 4)));
        Assert.Equal("joy:0:4", a.Settings.IntercomPtt);
        // ATC got the same one afterwards.
        a.Settings.AtcMyPtt = "joy:0:4";
        Assert.Contains("ATC's now", a.Intercom.Status);
    }

    [Fact]
    public void WithoutAMicrophoneItSaysSoAndTriesAgainLater()
    {
        var t = new Table();
        Person a = new(t, "a"), b = new(t, "b");
        a.Sound.NoDevice = true;
        Run(3, a, b);
        Assert.Contains("No microphone", a.Intercom.Status);
        a.Sound.NoDevice = false;
        for (var i = 0; i < 40 && !a.Sound.IsOpen; i++) { Thread.Sleep(100); Run(1, a, b); }
        Assert.True(a.Sound.IsOpen);
        Assert.DoesNotContain("No microphone", a.Intercom.Status);
    }

    [Fact]
    public void AnotherDefaultDeviceIsTakenOver()
    {
        var t = new Table();
        Person a = new(t, "a"), b = new(t, "b");
        Run(2, a, b);
        a.Sound.Other = true;
        for (var i = 0; i < 30 && a.Sound.Opened < 2; i++) { Thread.Sleep(100); Run(1, a, b); }
        Assert.Equal(2, a.Sound.Opened);
    }

    [Fact]
    public void AVoiceFromSomebodyNotAboardIsIgnored()
    {
        var t = new Table();
        Person a = new(t, "a"), b = new(t, "b");
        Run(2, a, b);
        var stranger = new IntercomLine();
        for (var i = 0; i < 20; i++) b.Net.SendAll(stranger.Speak("stranger", Tone(400, i))!);
        Run(30, a, b);
        Assert.True(Hears(a, 400) < 0.03);
    }

    [Fact]
    public void ItIsOffUntilSomebodySwitchesItOn() => Assert.Equal(IntercomMode.Off, new Settings().Intercom);
}

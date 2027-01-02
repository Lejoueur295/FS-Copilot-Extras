namespace FsCopilot.Audio;

using Network;

// From the PC with the ATC app: who is on the radio now (empty: nobody), and whether it takes other people's voices at all.
public record AtcOnAir(string Host, string Who, bool Open) : INotForPassengers, IFromHost
{
    public class Codec : IPacketCodec<AtcOnAir>
    {
        public void Encode(AtcOnAir p, BinaryWriter bw) { bw.Write(p.Host); bw.Write(p.Who); bw.Write(p.Open); }
        public AtcOnAir Decode(BinaryReader br) => new(br.ReadString(), br.ReadString(), br.ReadBoolean());
    }
}

/// <summary>
/// One radio for the whole crew. Everybody hears ATC and each other's calls; one at a time talks, as on a real frequency:
/// whoever pressed first has it until they let go. The PC with the ATC app decides, because that is where the voices meet.
/// Whoever pressed while it was taken has to press again, or ATC would hear the second half of a sentence.
///
/// Only the rules and the order of the frames: no sound device and no keyboard, those are <see cref="AtcVoice"/>'s.
/// </summary>
internal sealed class AtcRadio : IDisposable
{
    public enum Answer { Silent, Talking, Busy, NotYours, Closed }

    private const long Quiet = 1500;          // no voice for so long: they are gone
    private const long Longest = 60_000;      // no call to ATC takes longer: a stuck key
    private const long Tail = 300;            // what is still on its way when they let go
    private const long Late = 500;            // a frame this soon after letting go is no new call
    private const int StartWith = 3, Most = 50;

    private readonly INetwork _net;
    private readonly string _self;
    private readonly Func<string?> _host;
    private readonly Func<string, bool> _may;
    private readonly Func<long> _now;
    private readonly CompositeDisposable _d = new();
    private readonly Lock _lock = new();

    // The PC with the ATC app.
    private bool _open, _ending;
    private string? _floor;
    private long _since, _last, _endAt;
    private readonly HashSet<string> _ignored = [];
    private readonly Dictionary<string, long> _released = new();
    private readonly SortedDictionary<uint, byte[]> _waiting = new();
    private uint _next;
    private bool _playing;
    private (string Who, bool Open)? _told;

    // Everybody else.
    private string? _toldHost, _onAir, _hearing;
    private bool _toldOpen = true, _pressed, _sending;
    private long _heardAt;
    private uint _seq;
    private Answer _answer;

    /// <summary>A colleague's call. True: another one than before, so nothing of the last one counts any more.</summary>
    public event Action<VoiceFrame, bool>? Heard;

    public AtcRadio(INetwork net, string self, Func<string?> host, Func<string, bool> may, Func<long>? now = null)
    {
        _net = net; _self = self; _host = host; _may = may; _now = now ?? (() => Environment.TickCount64);
        net.RegisterPacket<VoiceFrame, VoiceFrame.Codec>();
        net.RegisterPacket<VoicePtt, VoicePtt.Codec>();
        net.RegisterPacket<AtcOnAir, AtcOnAir.Codec>();
        _d.Add(net.Stream<VoicePtt>().Subscribe(OnPtt));
        _d.Add(net.Stream<VoiceFrame>().Subscribe(OnFrame));
        _d.Add(net.Stream<AtcOnAir>().Subscribe(OnAirIs));
        // Whoever is new doesn't know whether they can talk here.
        var known = new HashSet<string>();
        _d.Add(net.Peers.Subscribe(peers =>
        {
            var now2 = peers.Where(p => p.Connected).Select(p => p.PeerId).ToHashSet();
            var fresh = !now2.IsSubsetOf(known);
            known = now2;
            if (fresh && IsHost) Tell(again: true);
        }));
    }

    public void Dispose() => _d.Dispose();

    private bool IsHost => _host() == _self;

    /// <summary>Who is on the radio, as far as this PC knows.</summary>
    public string? OnAir
    {
        get
        {
            lock (_lock) return IsHost ? _floor : _host() is { } h && h == _toldHost ? _onAir : null;
        }
    }

    // ---- the PC with the ATC app -------------------------------------------------------------

    /// <summary>Other people's voices reach the ATC app here.</summary>
    public bool Open
    {
        get { lock (_lock) return _open; }
        set
        {
            lock (_lock)
                if (_open != value) { _open = value; Free(); _ignored.Clear(); }
            Tell();
        }
    }

    /// <summary>The ATC app's push-to-talk has to be down for somebody on another PC.</summary>
    public bool KeyDown { get { lock (_lock) return _floor is { } f && f != _self; } }

    /// <summary>This PC's own pilot. True while ATC should get their microphone.</summary>
    public bool Own(bool down)
    {
        bool mine, busy = false;
        lock (_lock)
        {
            if (down && !_pressed)
            {
                if (_floor is null || _ending) Take(_self); else busy = true;
            }
            else if (!down && _floor == _self) Free();
            _pressed = down;
            mine = down && _floor == _self;
            _last = mine ? _now() : _last;
            _answer = mine ? Answer.Talking : !down ? Answer.Silent : busy ? Answer.Busy : _answer;
        }
        Tell();
        return mine;
    }

    /// <summary>Their call, for the crew to hear: ATC gets it straight from the microphone.</summary>
    public void Share(byte[] opus) => Send(opus);

    /// <summary>Lets go of whoever went quiet or never lets go. Every 20 ms.</summary>
    public void Tick()
    {
        lock (_lock)
        {
            if (_floor is not { } f || f == _self) return;
            var now = _now();
            if (_ending ? _waiting.Count == 0 && !_playing || now >= _endAt : now - _last >= Quiet) Free();
            else if (now - _since >= Longest) { _ignored.Add(f); Free(); }
        }
        Tell();
    }

    /// <summary>The next 20 ms for the ATC app: a frame, a lost one to fill in, or nothing.</summary>
    public (byte[]? Opus, bool Conceal) Next()
    {
        lock (_lock)
        {
            if (!_playing)
            {
                if (_waiting.Count == 0 || _waiting.Count < StartWith && !_ending) return (null, false);
                _next = _waiting.Keys.First();
                _playing = true;
            }
            if (_waiting.Remove(_next, out var opus)) { _next++; return (opus, false); }
            if (_waiting.Count == 0) { _playing = false; return (null, false); }
            _next++;
            return (null, true);
        }
    }

    private void OnPtt(VoicePtt p)
    {
        if (!IsHost || p.From == _self) return;
        lock (_lock)
        {
            if (!_open) return;
            if (p.Down)
            {
                _ignored.Remove(p.From);
                _released.Remove(p.From);
                if (_floor == p.From && !_ending) return;
                if (!_may(p.From) || _floor is not null && !_ending) _ignored.Add(p.From);
                else Take(p.From);
            }
            else
            {
                _ignored.Remove(p.From);
                _released[p.From] = _now();
                if (_floor == p.From) { _ending = true; _endAt = _now() + Tail; }
            }
        }
        Tell();
    }

    private void OnFrame(VoiceFrame f)
    {
        if (f.From == _self) return;
        if (IsHost)
        {
            lock (_lock)
            {
                if (!_open) return;
                // The voice can be faster than the word that they pressed.
                if (_floor is null && !_ignored.Contains(f.From) && _may(f.From) &&
                    !(_released.TryGetValue(f.From, out var let) && _now() - let <= Late)) Take(f.From);
                if (_floor != f.From) return;
                _last = _now();
                if (_playing && f.Seq < _next) return;
                _waiting[f.Seq] = f.Opus;
                while (_waiting.Count > Most) _waiting.Remove(_waiting.Keys.First());
            }
            Tell();
        }
        bool another;
        lock (_lock)
        {
            var now = _now();
            var on = IsHost ? _floor : _host() == _toldHost ? _onAir : null;
            // Not told yet who has it: the first one that is heard.
            if (on is not null ? on != f.From : _hearing != f.From && now - _heardAt < Late) return;
            another = _hearing != f.From || now - _heardAt >= Late;
            _hearing = f.From; _heardAt = now;
        }
        Heard?.Invoke(f, another);
    }

    // Under the lock.
    private void Take(string who)
    {
        _floor = who; _ending = false;
        _since = _last = _now();
        _waiting.Clear(); _playing = false;
    }
    private void Free() { _floor = null; _ending = false; _waiting.Clear(); _playing = false; }

    private void Tell(bool again = false)
    {
        AtcOnAir say;
        lock (_lock)
        {
            if (!IsHost) { _told = null; return; }
            var now = (_floor ?? "", _open);
            if (_told == now && !again) return;
            _told = now;
            say = new(_self, now.Item1, now.Item2);
        }
        try { _net.SendAll(say); } catch (Exception e) { Log.Warning(e, "[Voice] Could not say who is on the radio"); }
    }

    // ---- everybody else ----------------------------------------------------------------------

    public bool MayTalk => _may(_self);

    /// <summary>Why nothing goes out, or that it does.</summary>
    public Answer State { get { lock (_lock) return _answer; } }

    private void OnAirIs(AtcOnAir p)
    {
        if (p.Host != _host() || p.Host == _self) return;
        lock (_lock)
        {
            _toldHost = p.Host; _toldOpen = p.Open;
            _onAir = p.Who.Length == 0 ? null : p.Who;
        }
    }

    /// <summary>This pilot's push-to-talk. True while their voice goes out.</summary>
    public bool Press(bool down)
    {
        bool say = false, sending;
        lock (_lock)
        {
            var known = _host() == _toldHost;
            if (down && !_pressed)
            {
                _answer = !_may(_self) ? Answer.NotYours
                    : known && !_toldOpen ? Answer.Closed
                    : known && _onAir is { } o && o != _self ? Answer.Busy : Answer.Talking;
                _sending = say = _answer == Answer.Talking;
            }
            // Somebody else was a little faster.
            else if (down && _sending && known && _onAir is { } other && other != _self) { _sending = false; _answer = Answer.Busy; say = true; }
            else if (!down)
            {
                say = _sending; _sending = false; _answer = Answer.Silent;
            }
            _pressed = down;
            sending = _sending;
        }
        if (say)
            try { _net.SendAll(new VoicePtt(_self, sending)); }
            catch (Exception e) { Log.Warning(e, "[Voice] Could not send push-to-talk"); }
        return sending;
    }

    public void Speak(byte[] opus) { if (_sending) Send(opus); }

    private void Send(byte[] opus)
    {
        try { _net.SendAll(new VoiceFrame(_self, _seq++, opus), unreliable: true); }
        catch (Exception e) { Log.Debug(e, "[Voice] Could not send a frame"); }
    }
}

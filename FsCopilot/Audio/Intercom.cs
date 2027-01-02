namespace FsCopilot.Audio;

using Network;
using Simulation;

public enum IntercomMode { Off, PushToTalk, Open }

/// <summary>
/// The crew talks to each other inside FS Copilot: everybody in the session who switched it on hears everybody else who
/// did. ATC never gets it: it goes to the headphones only, and this pilot's microphone is off the intercom while they hold
/// their push-to-talk for ATC.
///
/// Off until switched on. The microphone is open only while somebody else is on the intercom too.
/// </summary>
public sealed class Intercom : IDisposable
{
    private const int Look = 2000, Retry = 3000;
    private readonly INetwork _net;
    private readonly Settings _settings;
    private readonly string _self;
    private readonly IIntercomSound _sound;
    private readonly Func<AtcVoice.Ptt, bool> _held;
    private readonly IntercomLine _line = new();
    private readonly VoiceGate _gate = new();
    private readonly EchoCanceller _echo = new();
    private volatile bool _another;
    private readonly CompositeDisposable _d = new();
    private readonly Lock _lock = new();
    private readonly Thread? _thread;
    private volatile bool _stop;

    private Dictionary<string, string> _aboard = new();      // peer: name
    private readonly HashSet<string> _on = [];
    private bool _open, _failed, _said, _talking;
    private long _tryAt, _lookAt, _showAt;
    private readonly float[] _read = new float[IntercomLine.Rate / 5], _mix = new float[IntercomLine.Frame];
    private float[] _frame = new float[IntercomLine.Frame];
    private int _fill;
    private string _was = "";

    /// <summary>Somebody came, went or talks, or the status is another.</summary>
    public event Action? Changed;

    public Intercom(INetwork net, ShareSwitch share, Settings settings)
        : this(net, settings, share.SelfId, new IntercomSound(), ptt => ptt.Held)
    {
        _thread = new Thread(Loop) { IsBackground = true, Name = "Intercom" };
        _thread.Start();
    }

    /// <summary>Without a thread: whoever makes it calls <see cref="Tick"/>.</summary>
    internal Intercom(INetwork net, Settings settings, string self, IIntercomSound sound, Func<AtcVoice.Ptt, bool> held)
    {
        _net = net; _settings = settings; _self = self; _sound = sound; _held = held;
        net.RegisterPacket<IntercomFrame, IntercomFrame.Codec>();
        net.RegisterPacket<IntercomOn, IntercomOn.Codec>();
        _d.Add(net.Stream<IntercomFrame>().Subscribe(f =>
        {
            if (Mode == IntercomMode.Off || f.From == _self) return;
            lock (_lock) if (!_aboard.ContainsKey(f.From)) return;
            _line.Hear(f);
        }));
        _d.Add(net.Stream<IntercomOn>().Subscribe(p =>
        {
            if (p.From == _self) return;
            lock (_lock) if (p.On) _on.Add(p.From); else _on.Remove(p.From);
            if (!p.On) _line.Forget(p.From);
            Changed?.Invoke();
        }));
        _d.Add(net.Peers.Subscribe(peers =>
        {
            var now = peers.Where(p => p.Connected).ToDictionary(p => p.PeerId, p => p.Name);
            string[] gone; bool more;
            lock (_lock)
            {
                gone = _aboard.Keys.Except(now.Keys).ToArray();
                more = now.Keys.Except(_aboard.Keys).Any();
                _aboard = now;
                foreach (var g in gone) _on.Remove(g);
            }
            foreach (var g in gone) _line.Forget(g);
            if (more && Mode != IntercomMode.Off) Tell(true);      // who just came doesn't know
            if (gone.Length > 0 || more) Changed?.Invoke();
        }));
        _said = Mode != IntercomMode.Off;
    }

    public void Dispose()
    {
        _stop = true;
        _d.Dispose();
        if (_thread is { IsAlive: true }) _thread.Join(500);
        Close();
    }

    // ---- what the window sets and shows ----------------------------------------------------

    public IntercomMode Mode
    {
        get => _settings.Intercom;
        set { if (_settings.Intercom == value) return; _settings.Intercom = value; _settings.Save(); Changed?.Invoke(); }
    }

    /// <summary>The id of the chosen microphone and output. None: Windows' own.</summary>
    public string? Mic { get => _settings.IntercomMic; set { _settings.IntercomMic = value; Chosen(); } }
    public string? Output { get => _settings.IntercomOutput; set { _settings.IntercomOutput = value; Chosen(); } }
    private void Chosen() { _settings.Save(); _another = true; Changed?.Invoke(); }

    public bool NoEcho { get => _settings.IntercomNoEcho; set { _settings.IntercomNoEcho = value; _settings.Save(); } }

    public AtcVoice.Ptt Key => AtcVoice.Ptt.Parse(_settings.IntercomPtt, 0);
    private AtcVoice.Ptt AtcKey => AtcVoice.Ptt.Parse(_settings.AtcMyPtt, _settings.AtcPttKey);

    /// <summary>False: that one is ATC's. One key for both would put every word to ATC on the intercom.</summary>
    public bool SetKey(AtcVoice.Ptt key)
    {
        if (Same(key, AtcKey) || Same(key, new(_settings.AtcPttKey, -1, 0))) return false;
        _settings.IntercomPtt = key.ToString();
        _settings.Save();
        Changed?.Invoke();
        return true;
    }

    private static bool Same(AtcVoice.Ptt a, AtcVoice.Ptt b) => a.ToString() == b.ToString();
    private static bool None(AtcVoice.Ptt p) => p.Joy < 0 && p.Vk <= 0;

    /// <summary>Everybody else on the intercom, and whether they talk.</summary>
    public IReadOnlyList<(string Name, bool Talks)> Crew
    {
        get
        {
            var talking = _line.Talking;
            lock (_lock) return _on.Where(_aboard.ContainsKey).Select(p => (_aboard[p], talking.Contains(p))).OrderBy(p => p.Item1, StringComparer.CurrentCulture).ToArray();
        }
    }

    public bool Talks => _talking;

    public string Status
    {
        get
        {
            if (Mode == IntercomMode.Off) return "The intercom is off.";
            if (_net is CrewNetwork { IsGuest: true }) return "The intercom is for the cockpit, passengers aren't on it.";
            if (Mode == IntercomMode.PushToTalk && None(Key)) return "Choose a push-to-talk for the intercom.";
            if (Mode == IntercomMode.PushToTalk && Same(Key, AtcKey)) return "That push-to-talk is ATC's now. Choose another one for the intercom.";
            bool nobody, alone;
            lock (_lock) { alone = _aboard.Count == 0; nobody = _on.Count == 0; }
            if (alone) return "Nobody else is in the session.";
            if (nobody) return "Nobody else has their intercom on.";
            if (_failed) return "No microphone or no output. Choose others, or check Windows' sound settings.";
            if (_talking) return "Talking to the crew…";
            return Mode == IntercomMode.PushToTalk ? $"Hold {Key.Name} to talk to the crew." : "Just talk: the microphone opens by itself.";
        }
    }

    // ---- the work --------------------------------------------------------------------------

    private void Loop()
    {
        while (!_stop)
        {
            try { Tick(); }
            catch (Exception e) { Log.Warning(e, "[Intercom] Sound error; starting again"); Fail(); }
            Thread.Sleep(_open ? 5 : 100);
        }
    }

    internal void Tick()
    {
        var on = Mode != IntercomMode.Off;
        if (on != _said) { _said = on; Tell(on); if (!on) _line.Clear(); }

        bool company;
        lock (_lock) company = _on.Count > 0;
        var now = Environment.TickCount64;
        if (!on || !company) { if (_open) Close(); _failed = false; Show(); return; }

        if (!_open)
        {
            if (now < _tryAt) return;
            try { _another = false; _sound.Open(Mic, Output); _open = true; _failed = false; _lookAt = now + Look; }
            catch (Exception e)
            {
                if (!_failed) Log.Warning("[Intercom] Could not open the sound: {Error}", e.Message);
                Fail(); Show(); return;
            }
        }
        else if (_another || now >= _lookAt)
        {
            _lookAt = now + Look; _another = false;
            if (_sound.Moved(Mic, Output)) { Log.Information("[Intercom] Another sound device now"); Close(); return; }
        }

        for (int n; (n = _sound.ReadPlayed(_read)) > 0;) _echo.Played(_read.AsSpan(0, n));
        for (int n; (n = _sound.Read(_read)) > 0;)
            for (var i = 0; i < n; i++)
            {
                _frame[_fill++] = _read[i];
                if (_fill == _frame.Length) 
                {
                    _fill = 0;
                    if (NoEcho) foreach (var clean in _echo.Clean(_frame)) Spoken(clean);
                    else Spoken(_frame);
                    _frame = new float[IntercomLine.Frame];
                }
            }

        while (_sound.Hungry)
        {
            _line.Mix(_mix);
            var gain = (float)Math.Clamp(_settings.IntercomVolume, 0, 1);
            for (var i = 0; i < _mix.Length; i++) _mix[i] *= gain;
            _sound.Play(_mix);
        }
        Show();
    }

    // 20 ms from this pilot's microphone.
    private void Spoken(float[] frame)
    {
        IReadOnlyList<float[]> send = [];
        if (_held(AtcKey)) _gate.Close();
        else if (Mode == IntercomMode.Open) send = _gate.Pass(frame, _settings.IntercomOpensAt);
        else if (!None(Key) && !Same(Key, AtcKey) && _held(Key)) send = [frame];
        _talking = send.Count > 0;
        foreach (var f in send)
            if (_line.Speak(_self, f) is { } packet)
                try { _net.SendAll(packet, unreliable: true); }
                catch (Exception e) { Log.Debug(e, "[Intercom] Could not send a frame"); }
    }

    private void Close() { _sound.Close(); _open = false; _talking = false; _fill = 0; _gate.Close(); _echo.Clear(); }
    private void Fail() { try { Close(); } catch { _open = false; } _failed = true; _tryAt = Environment.TickCount64 + Retry; }

    private void Tell(bool on)
    {
        try { _net.SendAll(new IntercomOn(_self, on)); }
        catch (Exception e) { Log.Warning(e, "[Intercom] Could not tell the others"); }
    }

    // The window hears of it when there is something new to read, ten times a second at most.
    private void Show()
    {
        var at = Environment.TickCount64;
        if (at < _showAt) return;
        _showAt = at + 100;
        var now = Status + string.Join("|", Crew);
        if (now == _was) return;
        _was = now;
        Changed?.Invoke();
    }
}

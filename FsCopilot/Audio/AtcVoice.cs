namespace FsCopilot.Audio;

using System.IO;
using System.Runtime.InteropServices;
using Concentus;
using Concentus.Enums;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using Network;
using Simulation;

/// <summary>
/// Talking to the ATC app (BeyondATC…) from every PC in the session. The ATC app runs on the PC that shares ATC
/// and listens to one microphone, so that PC plays a mix into a virtual microphone (by default
/// Steam's "Steam Streaming Microphone", already installed with Steam) that the ATC app uses:
/// <list type="bullet">
/// <item>its own pilot's microphone while that pilot holds push-to-talk;</item>
/// <item>the microphone of whoever else has the radio (<see cref="AtcRadio"/>), sent over the session while they hold
/// theirs, and the ATC app's push-to-talk key held down for them meanwhile.</item>
/// </list>
/// The other PCs only send while their pilot holds push-to-talk. ATC's answers already come back
/// through the ATC audio sharing, and everybody hears the crew's own calls too.
/// </summary>
public sealed class AtcVoice : IDisposable
{
    private const int Rate = AtcCapture.SampleRate, Frame = AtcCapture.FrameSamples;
    private static readonly WaveFormat Mono48 = WaveFormat.CreateIeeeFloatWaveFormat(Rate, 1);

    private readonly INetwork _net;
    private readonly ShareSwitch _share;
    private readonly Settings _settings;
    private readonly CompositeDisposable _d = new();
    private volatile bool _stop;
    private readonly Thread _thread;

    // what this PC is doing
    private enum Part { None, Relay, Talker }
    private Part _role;

    // microphone (both roles)
    private WasapiCapture? _mic;
    private BufferedWaveProvider? _micRaw;
    private ISampleProvider? _mic48;

    // relay: the virtual microphone
    private WasapiOut? _out;
    private BufferedWaveProvider? _ownToOut, _otherToOut;
    private IOpusDecoder? _decoder;
    private bool _keyHeldForOther;
    private readonly AtcRadio _radio;
    private readonly Crew? _crew;

    // The crew's calls to ATC, in this pilot's headphones: only while there is one.
    private AtcPlayer? _calls;
    private long _callAt;
    private readonly ConcurrentQueue<(VoiceFrame Frame, bool Another)> _heard = new();

    // relay through BeyondATC Bridge (BeyondATC on another PC): voice and push-to-talk go to the bridge
    private System.Net.Sockets.UdpClient? _bridge;
    private long _bridgeCheck, _pttSent;
    private bool _bridgePtt;

    // talker
    private IOpusEncoder? _encoder;
    private bool _wasTalking;
    private AtcRadio.Answer _was;

    public event Action<string>? Status;
    public string LastStatus { get; private set; } = "";

    // SayIntentions on this PC: its push-to-talk is a sim variable (documented), held for the other pilot.
    private const string SiPtt = "L:SIAI_CONTROL_PTT_COM";
    private readonly Connection.SimClient _sim;
    private bool _siHeld, _si;
    private long _siCheck;

    public AtcVoice(INetwork net, ShareSwitch share, Settings settings, Connection.SimClient sim, Crew? crew = null)
    {
        _crew = crew;
        _sim = sim;
        _net = net;
        _share = share;
        _settings = settings;
        _radio = new AtcRadio(net, share.SelfId, () => share.CurrentHost(ShareSwitch.Feature.Atc), peer => crew?.May(peer, CrewArea.Atc) ?? true);
        _d.Add(_radio);
        _radio.Heard += OnCall;
        _thread = new Thread(Loop) { IsBackground = true, Name = "ATC voice" };
        _thread.Start();
    }

    public void Dispose()
    {
        _stop = true;
        _d.Dispose();
        if (_thread.IsAlive) _thread.Join(500);
        Teardown();
        _calls?.Dispose(); _calls = null;
    }

    private void Say(string s) { if (s == LastStatus) return; LastStatus = s; Status?.Invoke(s); }

    // --------------------------------------------------------------------------------------- push-to-talk key

    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vk);
    [DllImport("user32.dll")] private static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
    [DllImport("user32.dll")] private static extern uint MapVirtualKey(uint code, uint type);

    [StructLayout(LayoutKind.Sequential)]
    private struct JoyInfoEx
    {
        public int Size, Flags, X, Y, Z, R, U, V, Buttons, ButtonNumber, Pov, Reserved1, Reserved2;
    }
    [DllImport("winmm.dll")] private static extern int joyGetPosEx(int id, ref JoyInfoEx info);

    private static int JoyButtons(int id)
    {
        var j = new JoyInfoEx { Size = Marshal.SizeOf<JoyInfoEx>(), Flags = 0xFF };   // JOY_RETURNALL
        return joyGetPosEx(id, ref j) == 0 ? j.Buttons : 0;
    }

    // This pilot's push-to-talk binding: a key (or mouse button), or a joystick button.
    public readonly record struct Ptt(int Vk, int Joy, int Button)
    {
        public static Ptt Parse(string? s, int fallbackVk)
        {
            var p = (s ?? "").Split(':');
            if (p.Length == 3 && p[0] == "joy" && int.TryParse(p[1], out var j) && int.TryParse(p[2], out var b)) return new(0, j, b);
            if (p.Length == 2 && p[0] == "key" && int.TryParse(p[1], out var k)) return new(k, -1, 0);
            return new(fallbackVk, -1, 0);
        }
        public override string ToString() => Joy >= 0 ? $"joy:{Joy}:{Button}" : $"key:{Vk}";
        public string Name => Joy >= 0 ? $"joystick {Joy + 1} button {Button + 1}" : KeyName(Vk);
        public bool Held => Joy >= 0 ? (JoyButtons(Joy) & (1 << Button)) != 0
                                     : Vk > 0 && (GetAsyncKeyState(Vk) & 0x8000) != 0;
    }

    private Ptt MyPtt => Ptt.Parse(_settings.AtcMyPtt, _settings.AtcPttKey);
    private bool PttHeld => !PressedByUs(MyPtt, _settings.AtcPttKey, _keyHeldForOther) && MyPtt.Held;

    // The ATC app's key, held down here for the other pilot, reads as held: with the same key as push-to-talk, ATC heard this
    // pilot's microphone too.
    internal static bool PressedByUs(Ptt mine, int atcKey, bool heldForOther) => heldForOther && mine.Joy < 0 && mine.Vk == atcKey;

    private static void Key(int vk, bool down)
    {
        var scan = (byte)MapVirtualKey((uint)vk, 0);
        uint flags = down ? 0u : 2u;                                    // KEYEVENTF_KEYUP
        if (vk is 0xA3 or 0xA5 or >= 0x21 and <= 0x2E) flags |= 1;     // right ctrl/alt, arrows…: extended
        keybd_event((byte)vk, scan, flags, UIntPtr.Zero);
    }

    // Name of a virtual-key code, for the card.
    public static string KeyName(int vk) => vk switch
    {
        0 => "none", 0xA2 => "Left Ctrl", 0xA3 => "Right Ctrl", 0xA0 => "Left Shift", 0xA1 => "Right Shift",
        0xA4 => "Left Alt", 0xA5 => "Right Alt", 0x14 => "Caps Lock", 0x20 => "Space", 0x09 => "Tab",
        >= 0x70 and <= 0x87 => "F" + (vk - 0x6F), >= 0x30 and <= 0x39 or >= 0x41 and <= 0x5A => ((char)vk).ToString(),
        >= 0x60 and <= 0x69 => "Num " + (vk - 0x60), 0x05 => "Mouse 4", 0x06 => "Mouse 5", 0x04 => "Middle mouse",
        _ => $"key {vk}",
    };

    // Waits up to 5 s for a key, mouse button or joystick button. Off the UI thread.
    public static Ptt? WaitForPtt(bool keysOnly)
    {
        Thread.Sleep(300);   // the click that asked
        var before = new int[16];
        for (int j = 0; j < 16; j++) before[j] = JoyButtons(j);   // buttons already held (or always on) don't count
        var until = Environment.TickCount64 + 5000;
        while (Environment.TickCount64 < until)
        {
            if (!keysOnly)
                for (int j = 0; j < 16; j++)
                {
                    var fresh = JoyButtons(j) & ~before[j];
                    if (fresh != 0) return new Ptt(0, j, System.Numerics.BitOperations.TrailingZeroCount(fresh));
                }
            var vk = AnyKey();
            if (vk > 0 && (vk > 0x06 || !keysOnly || vk >= 0x04)) return new Ptt(vk, -1, 0);
            Thread.Sleep(10);
        }
        return null;
    }

    private static int AnyKey()
    {
        {
            for (int vk = 0x04; vk <= 0xFE; vk++)
            {
                if (vk is 0x10 or 0x11 or 0x12) continue;   // generic shift/ctrl/alt: the left/right ones say more
                if ((GetAsyncKeyState(vk) & 0x8000) != 0) return vk;
            }
        }
        return -1;
    }

    // ---------------------------------------------------------------------------------------

    private void Loop()
    {
        var clock = Stopwatch.StartNew();
        long next = 0, lastRole = -5000;
        while (!_stop)
        {
            var now = clock.ElapsedMilliseconds;
            if (now - lastRole > 1000) { lastRole = now; UpdateRole(); }
            if (_deviceLost)
            {
                Log.Information("[Voice] An audio device was unplugged or changed; starting again");
                Teardown();
                _role = Part.None;
            }
            if (now >= next)
            {
                next += 20;
                if (next < now - 500) next = now;
                Listen();
                try { if (_role == Part.Relay) RelayTick(); else if (_role == Part.Talker) TalkerTick(); }
                catch (Exception e) { Log.Warning(e, "[Voice] Audio error; starting again"); Teardown(); _role = Part.None; }
            }
            Thread.Sleep(2);
        }
    }

    private void UpdateRole()
    {
        var host = _share.CurrentHost(ShareSwitch.Feature.Atc);
        var want = !_settings.AtcTalk || host is null ? Part.None
            : host == _share.SelfId ? Part.Relay : Part.Talker;
        if (want == Part.None) _radio.Open = false;      // the others are told
        if (want == _role) return;
        Teardown();
        _role = want;
        try
        {
            if (want == Part.Relay) StartRelay();
            else if (want == Part.Talker) StartTalker();
            else Say(_settings.AtcTalk ? "Not sharing ATC" : "Off");
        }
        catch (Exception e)
        {
            Log.Warning(e, "[Voice] Could not start");
            Say("Could not open the audio devices: " + e.Message);
            Teardown();
            _role = Part.None;
        }
    }

    private void Teardown()
    {
        if (_keyHeldForOther) { Key(_settings.AtcPttKey, false); _keyHeldForOther = false; }
        if (_siHeld) { SiPress(false); _siHeld = false; }
        if (_bridge != null)
        {
            if (_bridgePtt) try { _bridge.Send([(byte)'F', (byte)'S', (byte)'C', (byte)'V', 3], 5); } catch { }
            _bridge.Dispose(); _bridge = null; _bridgePtt = false;
        }
        _radio.Open = false;
        if (_role == Part.Talker) _radio.Press(false); else _radio.Own(false);
        _wasTalking = false; _was = AtcRadio.Answer.Silent;
        var (mic, output) = (_mic, _out);
        _mic = null; _out = null;          // first: stopping them here isn't losing them
        try { mic?.StopRecording(); mic?.Dispose(); } catch { }
        try { output?.Stop(); output?.Dispose(); } catch { }
        _deviceLost = false;
        _micRaw = null; _mic48 = null; _ownToOut = _otherToOut = null;
        _decoder = null; _encoder = null;
    }

    // Unplugged, or its format changed: Windows only ends the recording or playback, nothing else fails.
    private volatile bool _deviceLost;

    private void OpenMic()
    {
        using var devices = new MMDeviceEnumerator();
        var dev = devices.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications);
        var mic = _mic = new WasapiCapture(dev, true, 20);
        mic.RecordingStopped += (_, _) => { if (ReferenceEquals(_mic, mic)) _deviceLost = true; };
        _micRaw = new BufferedWaveProvider(_mic.WaveFormat) { DiscardOnBufferOverflow = true, BufferDuration = TimeSpan.FromSeconds(1) };
        _mic.DataAvailable += (_, e) => _micRaw?.AddSamples(e.Buffer, 0, e.BytesRecorded);
        ISampleProvider s = _micRaw.ToSampleProvider();
        if (s.WaveFormat.Channels == 2) s = new StereoToMonoSampleProvider(s);
        else if (s.WaveFormat.Channels > 2) s = new MultiplexingSampleProvider(new[] { s }, 1);
        if (s.WaveFormat.SampleRate != Rate) s = new WdlResamplingSampleProvider(s, Rate);
        _mic48 = s;
        _mic.StartRecording();
        Log.Information("[Voice] Microphone: {Device} ({Format})", dev.FriendlyName, _mic.WaveFormat);
    }

    // Reads what the microphone has (48 kHz mono), empty when nothing is buffered.
    private int ReadMic(float[] buf)
    {
        if (_mic48 == null || _micRaw == null) return 0;
        // Only as much as is there: the resampler and converters would block-pad otherwise.
        var srcFrames = _micRaw.BufferedBytes / _micRaw.WaveFormat.BlockAlign;
        var outFrames = (int)((long)srcFrames * Rate / _micRaw.WaveFormat.SampleRate) - 64;
        if (outFrames <= 0) return 0;
        return _mic48.Read(buf, 0, Math.Min(buf.Length, outFrames));
    }

    // ---- this PC runs the ATC app ----------------------------------------------------------

    private static MMDevice? FindRender(string name)
    {
        using var devices = new MMDeviceEnumerator();
        return devices.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active)
            .FirstOrDefault(d => d.FriendlyName.Contains(name, StringComparison.OrdinalIgnoreCase));
    }

    // Is BeyondATC Bridge's co-pilot link answering on this PC?
    private bool BridgeAnswers()
    {
        try
        {
            using var u = new System.Net.Sockets.UdpClient();
            u.Client.ReceiveTimeout = 300;
            u.Connect("127.0.0.1", _settings.AtcBridgePort);
            u.Send("FSCV\0"u8.ToArray());
            var ep = new System.Net.IPEndPoint(System.Net.IPAddress.Any, 0);
            var r = u.Receive(ref ep);
            return r.Length >= 5 && r[0] == 'F' && r[1] == 'S' && r[2] == 'C' && r[3] == 'V' && r[4] == 0;
        }
        catch { return false; }
    }

    private void StartRelay()
    {
        _bridgeCheck = Environment.TickCount64;
        if (BridgeAnswers())
        {
            _bridge = new System.Net.Sockets.UdpClient();
            _bridge.Connect("127.0.0.1", _settings.AtcBridgePort);
            _decoder = OpusCodecFactory.CreateDecoder(Rate, 1);
            Log.Information("[Voice] Relaying through BeyondATC Bridge (port {Port})", _settings.AtcBridgePort);
            Say("Relaying through BeyondATC Bridge: your own microphone and push-to-talk stay in the bridge");
            _radio.Open = true;
            return;
        }
        var name = string.IsNullOrWhiteSpace(_settings.AtcVirtualMic) ? "Steam Streaming Microphone" : _settings.AtcVirtualMic!;
        var dev = FindRender(name);
        if (dev == null)
        {
            Say($"No \"{name}\" output found: install Steam (or a virtual cable) for the rest of the crew to talk to ATC");
            _role = Part.None;
            return;
        }
        _ownToOut = new BufferedWaveProvider(Mono48) { DiscardOnBufferOverflow = true, BufferDuration = TimeSpan.FromSeconds(1), ReadFully = true };
        _otherToOut = new BufferedWaveProvider(Mono48) { DiscardOnBufferOverflow = true, BufferDuration = TimeSpan.FromSeconds(1), ReadFully = true };
        var mix = new MixingSampleProvider(new[] { _ownToOut.ToSampleProvider(), _otherToOut.ToSampleProvider() }) { ReadFully = true };
        var output = _out = new WasapiOut(dev, AudioClientShareMode.Shared, true, 40);
        output.PlaybackStopped += (_, _) => { if (ReferenceEquals(_out, output)) _deviceLost = true; };
        _out.Init(mix);
        _out.Play();
        _decoder = OpusCodecFactory.CreateDecoder(Rate, 1);
        _encoder = OpusCodecFactory.CreateEncoder(Rate, 1, OpusApplication.OPUS_APPLICATION_VOIP);
        _encoder.Bitrate = 32_000;
        OpenMic();
        _radio.Open = true;
        Log.Information("[Voice] Relaying to {Device}", dev.FriendlyName);
        Say($"Set the ATC app's microphone to \"{name}\". Your push-to-talk: {MyPtt.Name}");
    }

    private readonly float[] _micBuf = new float[Rate];
    private readonly short[] _pcm = new short[Frame];
    private readonly float[] _pcmF = new float[Frame];

    private void RelayTick()
    {
        // The bridge came or went: start the relay again the other way.
        if (Environment.TickCount64 - _bridgeCheck > 5000)
        {
            _bridgeCheck = Environment.TickCount64;
            if (BridgeAnswers() != (_bridge != null)) { Teardown(); _role = Part.None; return; }
        }
        _radio.Tick();
        if (_bridge != null) { BridgeTick(); return; }

        // Our own pilot: into the virtual microphone while they hold push-to-talk and have the radio.
        var n = ReadMic(_micBuf);
        var own = _radio.Own(PttHeld);
        if (own != _wasTalking) { _wasTalking = own; _frameFill = 0; }
        if (n > 0 && own && _ownToOut != null)
        {
            _ownToOut.AddSamples(ToBytes(_micBuf, n), 0, n * 4);
            if (_settings.AtcHearCrew) Encode(n, _radio.Share);      // the crew hears it too
        }
        Refused();

        // Whoever else has the radio: their next 20 ms.
        var (opus, conceal) = _radio.Next();
        if ((opus != null || conceal) && _decoder != null && _otherToOut != null)
        {
            var got = conceal ? _decoder.Decode(ReadOnlySpan<byte>.Empty, _pcm, Frame) : _decoder.Decode(opus, _pcm, Frame);
            for (int i = 0; i < got; i++) _pcmF[i] = _pcm[i] / 32768f;
            _otherToOut.AddSamples(ToBytes(_pcmF, got), 0, got * 4);
        }

        // Hold the ATC app's push-to-talk for the other pilot (released if they go quiet).
        var want = _radio.KeyDown;
        if (Environment.TickCount64 - _siCheck > 5000)
        {
            _siCheck = Environment.TickCount64;
            var si = AtcApps.Oldest("SayIntentions") != null;
            if (si != _si) { _si = si; Log.Information("[Voice] SayIntentions {State} on this PC", si ? "found" : "not running"); }
        }
        if (_si && _settings.AtcPressForOther)
        {
            // Its own push-to-talk variable: no key to bind, and it can't type into another window.
            if (want != _siHeld)
            {
                SiPress(want);
                _siHeld = want;
                Log.Information("[Voice] Other pilot {State} ({Var})", want ? "talking" : "done", SiPtt);
                Say(want ? $"{OnRadio} is talking to ATC (SayIntentions)" : $"Relaying. Your push-to-talk: {MyPtt.Name}");
            }
            return;
        }
        if (_siHeld) { SiPress(false); _siHeld = false; }
        if (want != _keyHeldForOther && _settings.AtcPttKey > 0 && _settings.AtcPressForOther)
        {
            if (!want && PttHeld && !_keyHeldForOther) { }      // our own pilot holds it: leave it
            else Key(_settings.AtcPttKey, want);
            _keyHeldForOther = want;
            Log.Information("[Voice] Other pilot {State} ({Key})", want ? "talking" : "done", KeyName(_settings.AtcPttKey));
            Say(want ? $"{OnRadio} is talking to ATC" : $"Relaying. Your push-to-talk: {MyPtt.Name}");
        }
    }

    private void SiPress(bool down)
    {
        try { _sim.SetVar(SiPtt, "Number", down ? 1.0 : 0.0); }
        catch (Exception e) { Log.Warning("[Voice] Could not set {Var}: {Message}", SiPtt, e.Message); }
    }

    private readonly byte[] _bridgeMsg = new byte[5 + Frame * 2];

    // Relay through BeyondATC Bridge: the other pilot's voice (PCM) and push-to-talk.
    private void BridgeTick()
    {
        var (opus, conceal) = _radio.Next();
        if ((opus != null || conceal) && _decoder != null)
        {
            var got = conceal ? _decoder.Decode(ReadOnlySpan<byte>.Empty, _pcm, Frame) : _decoder.Decode(opus, _pcm, Frame);
            "FSCV"u8.CopyTo(_bridgeMsg); _bridgeMsg[4] = 1;
            Buffer.BlockCopy(_pcm, 0, _bridgeMsg, 5, got * 2);
            try { _bridge!.Send(_bridgeMsg, 5 + got * 2); } catch { }
        }
        var want = _radio.KeyDown;
        var now = Environment.TickCount64;
        // Repeated while held: the bridge lets go by itself if FS Copilot goes quiet.
        if (want != _bridgePtt || (want && now - _pttSent > 500))
        {
            try { _bridge!.Send([(byte)'F', (byte)'S', (byte)'C', (byte)'V', (byte)(want ? 2 : 3)], 5); } catch { }
            _pttSent = now;
            if (want != _bridgePtt)
            {
                _bridgePtt = want;
                Log.Information("[Voice] Other pilot {State} (through the bridge)", want ? "talking" : "done");
                Say(want ? $"{OnRadio} is talking to ATC (through BeyondATC Bridge)" : "Relaying through BeyondATC Bridge");
            }
        }
    }

    // ---- everybody: who is on the radio, and what they say ---------------------------------

    private string OnRadio => _radio.OnAir is { } p ? p == _share.SelfId ? "You" : Name(p) : "Nobody";
    private string Name(string peer) => _crew?.Others.FirstOrDefault(o => o.Id == peer).Name is { Length: > 0 } name ? name : peer;

    // A colleague calls ATC. ATC's own voice comes another way.
    private void OnCall(VoiceFrame f, bool another)
    {
        if (_settings.AtcHearCrew && _heard.Count < 100) _heard.Enqueue((f, another));
    }

    // Not where the frames come in: opening the output takes a moment, and everything else from the network would wait.
    private void Listen()
    {
        while (_heard.TryDequeue(out var h))
        {
            _callAt = Environment.TickCount64;
            _calls ??= new AtcPlayer();
            _calls.Volume = (float)_settings.AtcVolume;
            _calls.Muted = _settings.AtcMuted;
            if (h.Another) _calls.Restart();
            _calls.Enqueue(h.Frame.Seq, h.Frame.Opus);
        }
        // Half a minute without a call: the output isn't kept open for nothing.
        if (_calls != null && Environment.TickCount64 - _callAt > 30_000) { _calls.Dispose(); _calls = null; }
    }

    // They hold the key and nothing goes out: a sound and why, once.
    private void Refused()
    {
        var now = _radio.State;
        if (now == _was) return;
        _was = now;
        if (now is AtcRadio.Answer.Silent or AtcRadio.Answer.Talking) return;
        var why = now switch
        {
            AtcRadio.Answer.Busy => $"{OnRadio} is talking to ATC. Press again when they are done.",
            AtcRadio.Answer.Closed => "The PC with the ATC app can't take other voices: it has no virtual microphone, or the crew's voices are off there.",
            _ => "Talking to ATC isn't one of your areas. The captain or the host can change that in the Crew tab."
        };
        Say(why);
        UiSounds.Play("disconnect");
        Accessibility.Announcer.Say(why);
    }

    // ---- this PC talks to the other PC's ATC app -------------------------------------------

    private void StartTalker()
    {
        _encoder = OpusCodecFactory.CreateEncoder(Rate, 1, OpusApplication.OPUS_APPLICATION_VOIP);
        _encoder.Bitrate = 32_000;
        OpenMic();
        Say($"Hold {MyPtt.Name} to talk to ATC");
    }

    private readonly float[] _frameBuf = new float[Frame];
    private int _frameFill;
    private readonly byte[] _encoded = new byte[AtcFrame.MaxOpusBytes];

    private void TalkerTick()
    {
        var n = ReadMic(_micBuf);
        var talking = _radio.Press(PttHeld);
        if (talking != _wasTalking)
        {
            _wasTalking = talking;
            _frameFill = 0;
            Log.Information("[Voice] On the radio: {State}", talking ? "yes" : "no");
        }
        Refused();
        if (talking) Say("Talking to ATC…");
        else if (_radio.State == AtcRadio.Answer.Silent) Say(_radio.OnAir is { } p && p != _share.SelfId ? $"{Name(p)} is talking to ATC"
            : _radio.MayTalk ? $"Hold {MyPtt.Name} to talk to ATC" : "You hear ATC. Talking to it isn't one of your areas (Crew tab).");
        if (talking) Encode(n, _radio.Speak);
    }

    private void Encode(int n, Action<byte[]> send)
    {
        if (_encoder == null) return;
        for (int i = 0; i < n; i++)
        {
            _frameBuf[_frameFill++] = _micBuf[i];
            if (_frameFill < Frame) continue;
            _frameFill = 0;
            for (int k = 0; k < Frame; k++) _pcm[k] = (short)Math.Clamp(_frameBuf[k] * 32767f, -32768, 32767);
            var len = _encoder.Encode(_pcm, Frame, _encoded, _encoded.Length);
            if (len > 0) send(_encoded.AsSpan(0, len).ToArray());
        }
    }

    private byte[] _bytes = new byte[Rate * 4];
    private byte[] ToBytes(float[] f, int n)
    {
        if (_bytes.Length < n * 4) _bytes = new byte[n * 4];
        Buffer.BlockCopy(f, 0, _bytes, 0, n * 4);
        return _bytes;
    }
}

// 20 ms of a pilot's voice for the ATC app on the other PC.
public record VoiceFrame(string From, uint Seq, byte[] Opus) : INotForPassengers
{
    public class Codec : IPacketCodec<VoiceFrame>
    {
        public void Encode(VoiceFrame p, BinaryWriter bw) { bw.Write(p.From); bw.Write(p.Seq); bw.Write((ushort)p.Opus.Length); bw.Write(p.Opus); }
        public VoiceFrame Decode(BinaryReader br)
        {
            var from = br.ReadString(); var seq = br.ReadUInt32(); var len = br.ReadUInt16();
            if (len > AtcFrame.MaxOpusBytes) throw new InvalidDataException($"{len} byte voice frame");
            return new(from, seq, br.ReadBytes(len));
        }
    }
}

// A pilot pressed or released push-to-talk.
public record VoicePtt(string From, bool Down)
{
    public class Codec : IPacketCodec<VoicePtt>
    {
        public void Encode(VoicePtt p, BinaryWriter bw) { bw.Write(p.From); bw.Write(p.Down); }
        public VoicePtt Decode(BinaryReader br) => new(br.ReadString(), br.ReadBoolean());
    }
}

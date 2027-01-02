namespace FsCopilot.Audio;

using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

/// <summary>The microphone and the headphones, 48 kHz mono. Apart from the intercom, so that it can be tested without them.</summary>
internal interface IIntercomSound
{
    /// <summary>Opens both. Throws when there is no such device.</summary>
    void Open();
    void Close();
    /// <summary>Windows uses another device now than the one that is open.</summary>
    bool Moved();
    /// <summary>What the microphone has so far.</summary>
    int Read(float[] into);
    /// <summary>The headphones need another 20 ms.</summary>
    bool Hungry { get; }
    void Play(float[] frame);
}

/// <summary>Windows' default communications microphone and default output.</summary>
internal sealed class IntercomSound : IIntercomSound
{
    private const int Rate = IntercomLine.Rate;
    private static readonly TimeSpan Ahead = TimeSpan.FromMilliseconds(40);

    private WasapiCapture? _mic;
    private BufferedWaveProvider? _raw, _toOut;
    private ISampleProvider? _mic48;
    private WasapiOut? _out;
    private string? _micId, _outId;
    private readonly byte[] _bytes = new byte[IntercomLine.Frame * 4];
    private volatile Exception? _broken;

    public void Open()
    {
        Close();
        using var devices = new MMDeviceEnumerator();
        var mic = devices.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications);
        var speaker = devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        _micId = mic.ID; _outId = speaker.ID;

        _mic = new WasapiCapture(mic, true, 20);
        var raw = _raw = new BufferedWaveProvider(_mic.WaveFormat) { DiscardOnBufferOverflow = true, ReadFully = false, BufferDuration = TimeSpan.FromSeconds(1) };
        _mic.DataAvailable += (_, e) => raw.AddSamples(e.Buffer, 0, e.BytesRecorded);
        _mic.RecordingStopped += (_, e) => { if (e.Exception != null) _broken = e.Exception; };
        var s = raw.ToSampleProvider();
        if (s.WaveFormat.Channels == 2) s = new StereoToMonoSampleProvider(s);
        else if (s.WaveFormat.Channels > 2) s = new MultiplexingSampleProvider([s], 1);
        if (s.WaveFormat.SampleRate != Rate) s = new WdlResamplingSampleProvider(s, Rate);
        _mic48 = s;

        _toOut = new BufferedWaveProvider(WaveFormat.CreateIeeeFloatWaveFormat(Rate, 1)) { DiscardOnBufferOverflow = true };
        _out = new WasapiOut(speaker, AudioClientShareMode.Shared, true, 50);
        _out.PlaybackStopped += (_, e) => { if (e.Exception != null) _broken = e.Exception; };
        _out.Init(_toOut);
        _out.Play();
        _mic.StartRecording();
        Log.Information("[Intercom] Microphone {Mic}, output {Out}", mic.FriendlyName, speaker.FriendlyName);
    }

    public void Close()
    {
        try { _mic?.StopRecording(); _mic?.Dispose(); } catch { /* it was pulled out */ }
        try { _out?.Stop(); _out?.Dispose(); } catch { /* same */ }
        _mic = null; _out = null; _raw = null; _toOut = null; _mic48 = null; _micId = _outId = null; _broken = null;
    }

    public bool Moved()
    {
        if (_broken is { } e) throw new InvalidOperationException("The sound device stopped", e);
        try
        {
            using var devices = new MMDeviceEnumerator();
            using var mic = devices.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications);
            using var speaker = devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            return mic.ID != _micId || speaker.ID != _outId;
        }
        catch { return false; }      // none at all right now: what is open stays
    }

    public int Read(float[] into)
    {
        if (_mic48 == null || _raw == null) return 0;
        // Only as much as is there: the resampler would fill up with silence.
        var there = _raw.BufferedBytes / _raw.WaveFormat.BlockAlign;
        var n = (int)((long)there * Rate / _raw.WaveFormat.SampleRate) - 64;
        return n <= 0 ? 0 : _mic48.Read(into, 0, Math.Min(into.Length, n));
    }

    // Filled as fast as the device empties it: counted by our own clock, it would run full or dry in a long flight.
    public bool Hungry => _toOut is { } o && o.BufferedDuration < Ahead;

    public void Play(float[] frame)
    {
        Buffer.BlockCopy(frame, 0, _bytes, 0, _bytes.Length);
        _toOut?.AddSamples(_bytes, 0, _bytes.Length);
    }
}

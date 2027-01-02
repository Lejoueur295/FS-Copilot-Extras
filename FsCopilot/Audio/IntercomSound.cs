namespace FsCopilot.Audio;

using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

/// <summary>The microphone and the headphones, 48 kHz mono. Apart from the intercom, so that it can be tested without them.</summary>
internal interface IIntercomSound
{
    /// <summary>Opens both: the ones with these ids, or Windows' own when it is none or not there. Throws when there is none at all.</summary>
    void Open(string? mic, string? output);
    void Close();
    /// <summary>Others would be opened now than the ones that are open.</summary>
    bool Moved(string? mic, string? output);
    /// <summary>What the microphone has so far.</summary>
    int Read(float[] into);
    /// <summary>What the output has played so far, whatever program it came from: the echo in the microphone is made of it.</summary>
    int ReadPlayed(float[] into);
    /// <summary>The headphones need another 20 ms.</summary>
    bool Hungry { get; }
    void Play(float[] frame);
}

/// <summary>The chosen microphone and output, or Windows' default communications microphone and default output.</summary>
internal sealed class IntercomSound : IIntercomSound
{
    private const int Rate = IntercomLine.Rate;
    private static readonly TimeSpan Ahead = TimeSpan.FromMilliseconds(40);

    private WasapiCapture? _mic, _all;
    private BufferedWaveProvider? _raw, _toOut, _allRaw;
    private ISampleProvider? _mic48, _all48;
    private WasapiOut? _out;
    private string? _micId, _outId;
    private readonly byte[] _bytes = new byte[IntercomLine.Frame * 4];
    private volatile Exception? _broken;

    /// <summary>Every microphone (or output) that is there, to choose from.</summary>
    public static IReadOnlyList<(string Id, string Name)> Devices(bool mics)
    {
        try
        {
            using var devices = new MMDeviceEnumerator();
            return devices.EnumerateAudioEndPoints(mics ? DataFlow.Capture : DataFlow.Render, DeviceState.Active)
                .Select(d => { using (d) return (d.ID, d.FriendlyName); }).OrderBy(d => d.FriendlyName, StringComparer.CurrentCulture).ToArray();
        }
        catch (Exception e) { Log.Warning("[Intercom] Could not list the sound devices: {Error}", e.Message); return []; }
    }

    private static MMDevice Find(MMDeviceEnumerator devices, bool mic, string? id)
    {
        if (!string.IsNullOrEmpty(id))
            try
            {
                var chosen = devices.GetDevice(id);
                if (chosen.State == DeviceState.Active) return chosen;
                chosen.Dispose();
            }
            catch { /* not on this PC any more */ }
        return mic ? devices.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications) : devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
    }

    public void Open(string? micId, string? outId)
    {
        Close();
        using var devices = new MMDeviceEnumerator();
        var mic = Find(devices, true, micId);
        var speaker = Find(devices, false, outId);
        _micId = mic.ID; _outId = speaker.ID;

        _mic = new WasapiCapture(mic, true, 20);
        var raw = _raw = new BufferedWaveProvider(_mic.WaveFormat) { DiscardOnBufferOverflow = true, ReadFully = false, BufferDuration = TimeSpan.FromSeconds(1) };
        _mic.DataAvailable += (_, e) => raw.AddSamples(e.Buffer, 0, e.BytesRecorded);
        _mic.RecordingStopped += (_, e) => { if (e.Exception != null) _broken = e.Exception; };
        _mic48 = Mono48(raw);

        _toOut = new BufferedWaveProvider(WaveFormat.CreateIeeeFloatWaveFormat(Rate, 1)) { DiscardOnBufferOverflow = true };
        _out = new WasapiOut(speaker, AudioClientShareMode.Shared, true, 50);
        _out.PlaybackStopped += (_, e) => { if (e.Exception != null) _broken = e.Exception; };
        _out.Init(_toOut);
        _out.Play();
        _mic.StartRecording();
        try
        {
            _all = new WasapiLoopbackCapture(speaker);
            var all = _allRaw = new BufferedWaveProvider(_all.WaveFormat) { DiscardOnBufferOverflow = true, ReadFully = false, BufferDuration = TimeSpan.FromSeconds(1) };
            _all.DataAvailable += (_, e) => all.AddSamples(e.Buffer, 0, e.BytesRecorded);
            _all48 = Mono48(all);
            _all.StartRecording();
        }
        catch (Exception e)
        {
            // The intercom works without it, only with the echo.
            Log.Warning("[Intercom] Can't hear what this PC plays, so no echo is taken out: {Error}", e.Message);
            try { _all?.Dispose(); } catch { }
            _all = null; _all48 = null; _allRaw = null;
        }
        Log.Information("[Intercom] Microphone {Mic}, output {Out}", mic.FriendlyName, speaker.FriendlyName);
    }

    private static ISampleProvider Mono48(BufferedWaveProvider raw)
    {
        var s = raw.ToSampleProvider();
        if (s.WaveFormat.Channels == 2) s = new StereoToMonoSampleProvider(s);
        else if (s.WaveFormat.Channels > 2) s = new MultiplexingSampleProvider([s], 1);
        return s.WaveFormat.SampleRate != Rate ? new WdlResamplingSampleProvider(s, Rate) : s;
    }

    public void Close()
    {
        try { _all?.StopRecording(); _all?.Dispose(); } catch { /* same */ }
        _all = null; _all48 = null; _allRaw = null;
        try { _mic?.StopRecording(); _mic?.Dispose(); } catch { /* it was pulled out */ }
        try { _out?.Stop(); _out?.Dispose(); } catch { /* same */ }
        _mic = null; _out = null; _raw = null; _toOut = null; _mic48 = null; _micId = _outId = null; _broken = null;
    }

    public bool Moved(string? micId, string? outId)
    {
        if (_broken is { } e) throw new InvalidOperationException("The sound device stopped", e);
        try
        {
            using var devices = new MMDeviceEnumerator();
            using var mic = Find(devices, true, micId);
            using var speaker = Find(devices, false, outId);
            return mic.ID != _micId || speaker.ID != _outId;
        }
        catch { return false; }      // none at all right now: what is open stays
    }

    public int Read(float[] into) => Read(_raw, _mic48, into);
    public int ReadPlayed(float[] into) => Read(_allRaw, _all48, into);

    private static int Read(BufferedWaveProvider? raw, ISampleProvider? from, float[] into)
    {
        if (raw == null || from == null) return 0;
        // Only as much as is there: the resampler would fill up with silence.
        var there = raw.BufferedBytes / raw.WaveFormat.BlockAlign;
        var n = (int)((long)there * Rate / raw.WaveFormat.SampleRate) - 64;
        return n <= 0 ? 0 : from.Read(into, 0, Math.Min(into.Length, n));
    }

    // Filled as fast as the device empties it: counted by our own clock, it would run full or dry in a long flight.
    public bool Hungry => _toOut is { } o && o.BufferedDuration < Ahead;

    public void Play(float[] frame)
    {
        Buffer.BlockCopy(frame, 0, _bytes, 0, _bytes.Length);
        _toOut?.AddSamples(_bytes, 0, _bytes.Length);
    }
}

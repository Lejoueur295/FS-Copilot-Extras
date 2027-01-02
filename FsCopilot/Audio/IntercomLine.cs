namespace FsCopilot.Audio;

using Concentus;
using Concentus.Enums;
using Network;

// 20 ms of somebody's voice for everybody in the cockpit. A pilot who takes a passenger seat for a while stays on it.
public record IntercomFrame(string From, uint Seq, byte[] Opus) : INotForPassengers, IFromHost
{
    public class Codec : IPacketCodec<IntercomFrame>
    {
        public void Encode(IntercomFrame p, BinaryWriter bw) { bw.Write(p.From); bw.Write(p.Seq); bw.Write((ushort)p.Opus.Length); bw.Write(p.Opus); }
        public IntercomFrame Decode(BinaryReader br)
        {
            var from = br.ReadString(); var seq = br.ReadUInt32(); var len = br.ReadUInt16();
            if (len > AtcFrame.MaxOpusBytes) throw new InvalidDataException($"{len} byte intercom frame");
            return new(from, seq, br.ReadBytes(len));
        }
    }
}

// Somebody switched their intercom on or off.
public record IntercomOn(string From, bool On) : INotForPassengers, IFromHost
{
    public class Codec : IPacketCodec<IntercomOn>
    {
        public void Encode(IntercomOn p, BinaryWriter bw) { bw.Write(p.From); bw.Write(p.On); }
        public IntercomOn Decode(BinaryReader br) => new(br.ReadString(), br.ReadBoolean());
    }
}

/// <summary>
/// Open microphone: opens at a level, and closes a moment after the last word. What came just before it opened is sent
/// too, or every first syllable would be missing.
/// </summary>
internal sealed class VoiceGate
{
    private const int Hold = 25, Before = 3;      // 20 ms each
    private readonly Queue<float[]> _before = new();
    private int _left;

    public bool IsOpen => _left > 0;

    /// <summary>The frames to send now: none, this one, or the last few and this one.</summary>
    public IReadOnlyList<float[]> Pass(float[] frame, double opensAtDb)
    {
        var wasOpen = IsOpen;
        if (Level(frame) >= opensAtDb) _left = Hold;
        else if (_left > 0) _left--;

        if (wasOpen && IsOpen) return [frame];
        if (IsOpen)
        {
            var all = _before.Append(frame).ToArray();
            _before.Clear();
            return all;
        }
        _before.Enqueue((float[])frame.Clone());
        while (_before.Count > Before) _before.Dequeue();
        return [];
    }

    public void Close() { _left = 0; _before.Clear(); }

    /// <summary>Loudness in dB below full scale.</summary>
    public static double Level(float[] frame)
    {
        double sum = 0;
        foreach (var s in frame) sum += s * s;
        return 10 * Math.Log10(sum / frame.Length + 1e-10);
    }
}

/// <summary>
/// The voices themselves, no sound device and no network: packs this pilot's, and mixes everybody else's. Each person
/// has their own buffer and decoder, so two who talk at once are both heard.
/// </summary>
internal sealed class IntercomLine
{
    public const int Rate = AtcCapture.SampleRate, Frame = AtcCapture.FrameSamples;
    private const int StartWith = 3;      // 60 ms: what the network's unevenness may take
    private const int Most = 15;          // further behind than that, the oldest goes
    private const int MostTalkers = 16;
    private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(120), Silent = TimeSpan.FromMilliseconds(300);

    private sealed class Talker
    {
        public readonly IOpusDecoder Decoder = OpusCodecFactory.CreateDecoder(Rate, 1);
        public readonly SortedDictionary<uint, byte[]> Waiting = new();
        public uint Next;
        public bool Playing;
        public DateTime Last;
    }

    private readonly Lock _lock = new();
    private readonly Dictionary<string, Talker> _talkers = new();
    private readonly IOpusEncoder _encoder = OpusCodecFactory.CreateEncoder(Rate, 1, OpusApplication.OPUS_APPLICATION_VOIP);
    private readonly byte[] _packed = new byte[AtcFrame.MaxOpusBytes];
    private readonly short[] _pcm = new short[Frame];
    private readonly Func<DateTime> _now;
    private uint _seq;

    public IntercomLine(Func<DateTime>? now = null)
    {
        _now = now ?? (() => DateTime.UtcNow);
        _encoder.Bitrate = 24_000;
    }

    public IntercomFrame? Speak(string self, float[] frame)
    {
        var pcm = new short[Frame];
        for (var i = 0; i < Frame; i++) pcm[i] = (short)Math.Clamp(frame[i] * 32767f, -32768, 32767);
        var n = _encoder.Encode(pcm, Frame, _packed, _packed.Length);
        return n <= 0 ? null : new(self, _seq++, _packed.AsSpan(0, n).ToArray());
    }

    public void Hear(IntercomFrame f)
    {
        lock (_lock)
        {
            if (!_talkers.TryGetValue(f.From, out var t))
            {
                if (_talkers.Count >= MostTalkers) return;
                _talkers[f.From] = t = new Talker();
            }
            t.Last = _now();
            if (t.Playing && f.Seq < t.Next && t.Next - f.Seq < 250) return;      // too late; far lower: their app started again
            if (t.Playing && f.Seq < t.Next) { t.Waiting.Clear(); t.Playing = false; }
            t.Waiting[f.Seq] = f.Opus;
            while (t.Waiting.Count > Most) t.Waiting.Remove(t.Waiting.Keys.First());
        }
    }

    public void Forget(string peer) { lock (_lock) _talkers.Remove(peer); }
    public void Clear() { lock (_lock) _talkers.Clear(); }

    public IReadOnlyList<string> Talking
    {
        get { lock (_lock) return _talkers.Where(t => _now() - t.Value.Last < Silent).Select(t => t.Key).Order(StringComparer.Ordinal).ToArray(); }
    }

    /// <summary>The next 20 ms of everybody together. False: nobody says anything.</summary>
    public bool Mix(float[] into)
    {
        Array.Clear(into);
        var any = false;
        lock (_lock)
            foreach (var t in _talkers.Values)
            {
                if (!t.Playing)
                {
                    if (t.Waiting.Count == 0 || t.Waiting.Count < StartWith && _now() - t.Last < Short) continue;
                    t.Next = t.Waiting.Keys.First();
                    t.Playing = true;
                }
                // Lost ones are filled in by the decoder; a long hole is no loss but a new sentence.
                if (t.Waiting.Count > 0 && t.Waiting.Keys.First() - t.Next > 5) t.Next = t.Waiting.Keys.First();
                byte[]? opus = null;
                if (!t.Waiting.Remove(t.Next, out opus) && t.Waiting.Count == 0) { t.Playing = false; continue; }
                t.Next++;
                try
                {
                    var n = opus != null ? t.Decoder.Decode(opus, _pcm, Frame) : t.Decoder.Decode(ReadOnlySpan<byte>.Empty, _pcm, Frame);
                    for (var i = 0; i < n && i < into.Length; i++) into[i] += _pcm[i] / 32768f;
                    any = true;
                }
                catch (Exception e) { Log.Debug(e, "[Intercom] A frame that is no voice"); }
            }
        // Two loud voices together: rounded off, not cut.
        if (any) for (var i = 0; i < into.Length; i++) if (Math.Abs(into[i]) > 0.8f) into[i] = MathF.CopySign(0.8f + 0.2f * MathF.Tanh((Math.Abs(into[i]) - 0.8f) / 0.2f), into[i]);
        return any;
    }
}

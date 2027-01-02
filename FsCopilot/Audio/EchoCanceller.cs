namespace FsCopilot.Audio;

/// <summary>
/// Takes out of the microphone what came from this PC's own loudspeakers: the others' voices, and the simulator and ATC too.
/// It learns how the room turns what was played into what the microphone hears (an adaptive filter of 300 ms, in blocks in the
/// frequency domain), works that out for every 20 ms and subtracts it. With a headset there is nothing to learn and nothing changes.
///
/// Two filters: one always learns, the other is the one in use and only takes over what has proved better. So a pilot who talks
/// while somebody else is heard doesn't spoil it.
/// </summary>
internal sealed class EchoCanceller
{
    private const int Hop = IntercomLine.Frame, Size = 2048, Bins = Size / 2 + 1, Parts = 15;
    private const int Ahead = 1;          // frames the played sound is ahead: the echo can't come before it
    private const int Most = 4;           // waiting for what was played no longer than that
    private const float Step = 0.35f, Floor = 1e-4f;

    private readonly Queue<float[]> _played = new(), _mic = new();
    private readonly float[] _part = new float[Hop];
    private int _fill;
    private bool _going;

    private readonly float[] _far = new float[Size];
    private readonly float[][] _xr = Rows(), _xi = Rows(), _wr = Rows(), _wi = Rows(), _ur = Rows(), _ui = Rows();
    private readonly float[] _power = new float[Bins];
    private readonly float[] _re = new float[Size], _im = new float[Size];
    private readonly float[] _guess = new float[Hop], _learn = new float[Hop];
    private int _at, _tidy, _better, _sound;
    private double _inUse, _learning, _leak = 0.5;
    private float _gain = 1;

    private static float[][] Rows() => Enumerable.Range(0, Parts).Select(_ => new float[Bins]).ToArray();

    public void Clear()
    {
        _played.Clear(); _mic.Clear(); _fill = 0; _going = false; _sound = 0;
        foreach (var rows in new[] { _xr, _xi, _wr, _wi, _ur, _ui }) foreach (var r in rows) Array.Clear(r);
        Array.Clear(_far); Array.Clear(_power);
        _inUse = _learning = 0; _leak = 0.5; _gain = 1; _better = 0;
    }

    /// <summary>What the loudspeakers got.</summary>
    public void Played(ReadOnlySpan<float> sound)
    {
        foreach (var s in sound)
        {
            _part[_fill++] = s;
            if (_fill < Hop) continue;
            _fill = 0;
            _played.Enqueue((float[])_part.Clone());
            // The microphone stands still: what is this old doesn't belong to anything any more.
            while (_played.Count > 2 * Most) _played.Dequeue();
        }
    }

    /// <summary>20 ms from the microphone in, as many out as can be done: none while it waits for what was played.</summary>
    public IEnumerable<float[]> Clean(float[] frame)
    {
        if (!_going && _played.Count == 0 && _mic.Count == 0) { yield return frame; yield break; }      // nothing heard of the output (yet)
        _mic.Enqueue(frame);
        while (_mic.Count > 0 && (_played.Count > (_going ? 0 : Ahead) || _mic.Count > Most))
        {
            if (!_going) { _going = true; for (var i = 0; i < Ahead && _played.TryDequeue(out var first); i++) Far(first); }
            // Two devices, two clocks: one frame too many now and then.
            if (_played.Count > Most) Far(_played.Dequeue());
            Far(_played.TryDequeue(out var far) ? far : new float[Hop]);
            yield return Near(_mic.Dequeue());
        }
    }

    private void Far(float[] sound)
    {
        Array.Copy(_far, Hop, _far, 0, Size - Hop);
        sound.CopyTo(_far, Size - Hop);
        _at = (_at + Parts - 1) % Parts;
        var loud = false;
        foreach (var s in sound) if (Math.Abs(s) > Floor) { loud = true; break; }
        _sound = loud ? Parts : Math.Max(0, _sound - 1);
        for (var i = 0; i < Bins; i++) _power[i] -= _xr[_at][i] * _xr[_at][i] + _xi[_at][i] * _xi[_at][i];
        if (_sound == 0) { Array.Clear(_xr[_at]); Array.Clear(_xi[_at]); }
        else
        {
            _far.CopyTo(_re, 0); Array.Clear(_im);
            Fft.Run(_re, _im, false);
            Array.Copy(_re, _xr[_at], Bins); Array.Copy(_im, _xi[_at], Bins);
        }
        for (var i = 0; i < Bins; i++) _power[i] = Math.Max(0, _power[i] + _xr[_at][i] * _xr[_at][i] + _xi[_at][i] * _xi[_at][i]);
    }

    private float[] Near(float[] mic)
    {
        if (_sound == 0) { _gain = 1; return mic; }      // nothing was played: not touched at all
        Guess(_ur, _ui, _guess);
        Guess(_wr, _wi, _learn);
        var use = new float[Hop]; var learn = new float[Hop];
        double m = 0, u = 0, l = 0, g = 0;
        for (var i = 0; i < Hop; i++)
        {
            use[i] = mic[i] - _guess[i]; learn[i] = mic[i] - _learn[i];
            m += mic[i] * mic[i]; u += use[i] * use[i]; l += learn[i] * learn[i]; g += _guess[i] * _guess[i];
        }
        Learn(learn);

        _inUse = _inUse * 0.8 + u; _learning = _learning * 0.8 + l;
        if (_learning < _inUse * 0.9) _better++; else _better = 0;
        if (_better >= 3) { Copy(_wr, _ur); Copy(_wi, _ui); _inUse = _learning; _better = 0; }
        // It went astray, somebody talks over it: back to what worked.
        else if (_learning > _inUse * 4 + 1e-3) { Copy(_ur, _wr); Copy(_ui, _wi); _learning = _inUse; }

        // Worse than without: the room changed (the headset came off). Not for this frame.
        if (u > m * 1.5) { Array.Copy(mic, use, Hop); u = m; g = m; }

        // What is left of the echo is a share of what was worked out. Nobody talks at the lowest share lately, so that is it.
        if (g > 1e-5)
        {
            var share = Math.Min(1, u / g);
            _leak = share < _leak ? _leak * 0.7 + share * 0.3 : Math.Min(1, _leak * 1.002 + 1e-6);
        }
        var rest = Math.Min(1, 3 * _leak * g / (u + 1e-9));
        var want = (float)Math.Max(0.05, 1 - rest);
        var from = _gain;
        _gain += (want - _gain) * (want > _gain ? 0.7f : 0.4f);
        for (var i = 0; i < Hop; i++) use[i] *= from + (_gain - from) * i / Hop;
        return use;
    }

    private void Guess(float[][] r, float[][] im, float[] into)
    {
        Array.Clear(_re); Array.Clear(_im);
        for (var p = 0; p < Parts; p++)
        {
            float[] xr = _xr[(_at + p) % Parts], xi = _xi[(_at + p) % Parts], wr = r[p], wi = im[p];
            for (var i = 0; i < Bins; i++)
            {
                _re[i] += xr[i] * wr[i] - xi[i] * wi[i];
                _im[i] += xr[i] * wi[i] + xi[i] * wr[i];
            }
        }
        Back();
        Array.Copy(_re, Size - Hop, into, 0, Hop);
    }

    private void Learn(float[] error)
    {
        Array.Clear(_re); Array.Clear(_im);
        error.CopyTo(_re, Size - Hop);
        Fft.Run(_re, _im, false);
        var er = new float[Bins]; var ei = new float[Bins];
        float mean = 0;
        foreach (var p in _power) mean += p;
        mean = mean / Bins * 0.05f + 1e-3f;
        for (var i = 0; i < Bins; i++) { var s = Step / (_power[i] + mean); er[i] = _re[i] * s; ei[i] = _im[i] * s; }
        for (var p = 0; p < Parts; p++)
        {
            float[] xr = _xr[(_at + p) % Parts], xi = _xi[(_at + p) % Parts], wr = _wr[p], wi = _wi[p];
            for (var i = 0; i < Bins; i++)
            {
                wr[i] += xr[i] * er[i] + xi[i] * ei[i];
                wi[i] += xr[i] * ei[i] - xi[i] * er[i];
            }
        }
        // Each part is 20 ms long: what runs over belongs to the next one. Three at a time, or it would be the most work of all.
        for (var k = 0; k < 3; k++)
        {
            _tidy = (_tidy + 1) % Parts;
            Array.Clear(_re); Array.Clear(_im);
            Array.Copy(_wr[_tidy], _re, Bins); Array.Copy(_wi[_tidy], _im, Bins);
            Back();
            Array.Clear(_re, Hop, Size - Hop); Array.Clear(_im);
            Fft.Run(_re, _im, false);
            Array.Copy(_re, _wr[_tidy], Bins); Array.Copy(_im, _wi[_tidy], Bins);
        }
    }

    // The other half of a real signal's spectrum is the mirror of the first.
    private void Back()
    {
        for (var i = 1; i < Size / 2; i++) { _re[Size - i] = _re[i]; _im[Size - i] = -_im[i]; }
        Fft.Run(_re, _im, true);
    }

    private static void Copy(float[][] from, float[][] to) { for (var p = 0; p < Parts; p++) Array.Copy(from[p], to[p], Bins); }

    private static class Fft
    {
        private static readonly float[] Cos = Enumerable.Range(0, Size / 2).Select(i => (float)Math.Cos(2 * Math.PI * i / Size)).ToArray();
        private static readonly float[] Sin = Enumerable.Range(0, Size / 2).Select(i => (float)Math.Sin(2 * Math.PI * i / Size)).ToArray();

        public static void Run(float[] re, float[] im, bool back)
        {
            for (int i = 1, j = 0; i < Size; i++)
            {
                var bit = Size >> 1;
                for (; (j & bit) != 0; bit >>= 1) j ^= bit;
                j ^= bit;
                if (i < j) { (re[i], re[j]) = (re[j], re[i]); (im[i], im[j]) = (im[j], im[i]); }
            }
            for (var len = 2; len <= Size; len <<= 1)
            {
                int half = len / 2, step = Size / len;
                for (var i = 0; i < Size; i += len)
                    for (int k = 0, t = 0; k < half; k++, t += step)
                    {
                        float wr = Cos[t], wi = back ? Sin[t] : -Sin[t];
                        int a = i + k, b = a + half;
                        float xr = re[b] * wr - im[b] * wi, xi = re[b] * wi + im[b] * wr;
                        re[b] = re[a] - xr; im[b] = im[a] - xi;
                        re[a] += xr; im[a] += xi;
                    }
            }
            if (!back) return;
            for (var i = 0; i < Size; i++) { re[i] /= Size; im[i] /= Size; }
        }
    }
}

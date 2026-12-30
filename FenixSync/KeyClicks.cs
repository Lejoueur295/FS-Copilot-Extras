namespace FenixSync;

// Reads the MCDU keys the way the Fenix cockpit writes them: a mouse click adds 1 on press and 1 again on release,
// so the value only grows and an odd one means "held". Tools that write 1 and then 0 give the same odd and even.
public sealed class KeyClicks(int keys, int perMcdu = 0)
{
    readonly double[] _old = new double[keys]; readonly long[] _downAt = new long[keys]; bool _have;

    public static bool Down(double v) => ((long)Math.Round(v) & 1) != 0;
    // The next value that means "pressed", and the next one that means "released".
    public static double Press(double v) => Math.Round(v) + (Down(v) ? 2 : 1);
    public static double Release(double v) => Math.Round(v) + (Down(v) ? 1 : 0);

    public double Value(int i) => _old[i];

    // One reading of one key. Calls clicked(key, how long it was held in ms) for every click that ended.
    public bool Read(int i, double v, bool own, long now, Action<int, int> clicked)
    {
        double grown = Math.Round(v) - Math.Round(_old[i]); bool was = Down(_old[i]), down = Down(v); _old[i] = v;
        if (!_have || own) { _downAt[i] = 0; return down; }
        // A quick click can start and end between two readings: the value then grew by 2.
        int steps = grown is > 0 and <= 8 ? (int)grown : was != down ? 1 : 0;
        for (; steps > 0; steps--)
        {
            if (was) End(i, now, clicked); else { Overtake(i, now, clicked); _downAt[i] = now; }
            was = !was;
        }
        return down;
    }
    void End(int i, long now, Action<int, int> clicked) { if (_downAt[i] != 0) clicked(i, (int)Math.Max(1, now - _downAt[i])); _downAt[i] = 0; }
    void Overtake(int i, long now, Action<int, int> clicked)
    {
        if (perMcdu <= 0) return; int from = i / perMcdu * perMcdu;
        foreach (int j in Enumerable.Range(from, Math.Min(perMcdu, keys - from)).Where(j => j != i && _downAt[j] != 0).OrderBy(j => _downAt[j]).ToArray()) End(j, now, clicked);
    }
    // The pilot holds this key now. Not for ever: a key left "pressed" must not stop the corrections.
    public bool Held(int i, long now) => _downAt[i] != 0 && now - _downAt[i] < 10000;
    // Call after every key was read once.
    public void Done() => _have = true;
}

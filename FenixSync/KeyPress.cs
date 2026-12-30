namespace FenixSync;

// One key pressed for the other pilot. The count must really go up: once for the press and once for the release.
public sealed class KeyPress(double start, int hold, Action<double> set)
{
    public const int Tries = 3; const int Frames = 3, Up = 60, Late = 250;
    readonly double _down = KeyClicks.Press(start); int _stage, _tries; long _frame, _at;
    // True when the aircraft never showed the press or the release.
    public bool Failed { get; private set; }

    // Call after every reading with the key's value now. Returns true when finished.
    public bool Step(double value, long frame, long now)
    {
        if (_stage == 0) { _stage = 1; Go(_down, frame, now); return false; }
        if (frame - _frame < Frames) return false;
        // Higher than asked: the pilot used the same key at the same moment. That counts as taken.
        bool seen = _stage == 1 ? value >= _down : value > _down && !KeyClicks.Down(value);
        if (!seen)
        {
            if (now - _at < Late) return false;
            if (_tries >= Tries) { Failed = true; return true; }
            Go(_stage == 1 ? _down : KeyClicks.Release(Math.Max(value, _down)), frame, now); return false;
        }
        if (now - _at < (_stage == 1 ? hold : Up)) return false;
        if (_stage == 2) return true;
        _stage = 2; _tries = 0; Go(KeyClicks.Release(value), frame, now);
        return false;
    }
    void Go(double v, long frame, long now) { _tries++; _frame = frame; _at = now; set(v); }
}

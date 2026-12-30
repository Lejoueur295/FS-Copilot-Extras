namespace FenixSync;

// Holds the next MCDU key back until the page that the last one opened is there. The Fenix drops a key that comes
// earlier: INIT and the right arrow 60 ms after it stayed on INIT, 300 ms after it opened FUEL PRED.
public sealed class PageWait
{
    const int Least = 250, Most = 1200;
    readonly string?[] _text = new string?[2]; readonly int[] _seen = new int[2], _before = new int[2]; readonly long[] _since = [-1, -1];
    // What an MCDU shows, each time it's read (another thread may call this).
    public void Shown(int cdu, string? text) { if (text != null && text != _text[cdu]) { _text[cdu] = text; Interlocked.Increment(ref _seen[cdu]); } }
    // What this MCDU showed when it was read last.
    public string? Text(int cdu) => _text[cdu];
    // A key goes down now.
    public void Pressing(int cdu) { _before[cdu] = Volatile.Read(ref _seen[cdu]); _since[cdu] = -1; }
    // A key that can open a page was let go.
    public void Released(int cdu, long now) => _since[cdu] = now;
    // The next key may go down: the screen has changed, or it won't any more.
    public bool Ready(int cdu, long now) => _since[cdu] < 0 || now - _since[cdu] is var t && (t >= Most || t >= Least && Volatile.Read(ref _seen[cdu]) != _before[cdu]);
}

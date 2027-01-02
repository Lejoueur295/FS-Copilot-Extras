namespace FsCopilot.Simulation;

/// <summary>
/// One thrust lever shared by the crew: the pilot who moved it last has it, the other PCs hold theirs at his position.
/// The hardware lever on a held PC stands somewhere else and keeps reporting that, so a value counts as moved only when
/// it's neither the held position nor where this pilot left his own lever. While an autothrottle drives the levers it does
/// so on every PC, never quite alike: then only a clear step away from the held position is a hand.
/// </summary>
/// <param name="travel">From idle to full, in the variable's own unit.</param>
public sealed class LeverShare(double travel)
{
    public const string Prefix = "fsc:lever:";
    private const long Follow = 1000;      // the lever may trail behind what was asked for
    private const long Silence = 3000;
    private readonly double _move = travel * 0.03, _same = travel * 0.01, _override = travel * 0.1, _off = travel * 0.002;
    private readonly Lock _gate = new();
    private readonly Queue<(long At, double Value)> _held = new();
    private double? _here, _own, _theirs;
    private long _heardAt;
    private bool _driven;

    public bool Mine { get; private set; }
    // Goes up with every take-over, the higher one is the later one.
    public long Turn { get; private set; }
    public double? Here { get { lock (_gate) return _here; } }

    // A session starts, or is back: the pilot in control's position counts until somebody moves a lever.
    public void Start(bool mine, long now)
    {
        lock (_gate) { Mine = mine; Turn = 0; if (!_driven) _own ??= _here; _theirs = null; _held.Clear(); _heardAt = now; }
    }

    /// <summary>The lever in this aircraft. True: this pilot has just taken it.</summary>
    /// <param name="driven">The autothrottle moves the levers now.</param>
    /// <param name="may">False: this pilot's role doesn't work the engines, the lever goes back to where it's held.</param>
    public bool Moved(double value, bool live, long now, bool driven = false, bool may = true, bool passenger = false)
    {
        lock (_gate)
        {
            _here = value;
            _driven = driven;
            if (passenger) return false;
            // Where the autothrottle puts it isn't where the hardware lever stands.
            if ((Mine || !live) && !driven) _own = value;
            if (Mine || !live || Held(value, now, driven ? _override : _same)) return false;
            if (driven && _held.Count == 0) return false;     // nothing heard from the other pilot yet: this is the autothrottle
            if (_own is not { } own) { _own = value; return false; }
            if (Math.Abs(value - own) <= _move) return false;
            _own = value;
            if (!may) return false;
            Take();
            return true;
        }
    }

    // The lever at the pilot who has it.
    public void Heard(double value, long now)
    {
        lock (_gate)
        {
            if (Mine) return;       // sent before he knew
            _theirs = value;
            _heardAt = now;
            // Some levers glide to where they are put: the way there from where it stood isn't a hand either.
            if (_held.Count == 0 && _here is { } from) _held.Enqueue((now, from));
            _held.Enqueue((now, value));
        }
    }

    // Another pilot has taken it. Both at the same moment: the pilot in control keeps it.
    public void Taken(long turn, bool inControl, long now)
    {
        lock (_gate)
        {
            if (turn < Turn || (turn == Turn && Mine && inControl)) return;
            Turn = turn;
            if (!Mine) return;
            Mine = false;
            if (!_driven) _own ??= _here;
            _theirs = null;
            _held.Clear();
            _heardAt = now;
        }
    }

    // Nobody has it any more (he left): the pilot in control does.
    public bool Orphan(bool inControl, long now)
    {
        lock (_gate)
        {
            if (Mine || !inControl || now - _heardAt < Silence) return false;
            Take();
            return true;
        }
    }

    // Where to put the lever now, null when it stands there.
    public double? Hold()
    {
        lock (_gate) return !Mine && _theirs is { } to && !(_here is { } at && Math.Abs(at - to) <= _off) ? to : null;
    }

    private void Take()
    {
        Mine = true;
        Turn++;
        _theirs = null;
        _held.Clear();
    }

    private bool Held(double value, long now, double near)
    {
        while (_held.Count > 1 && now - _held.Peek().At > Follow) _held.Dequeue();
        return _held.Count > 0 && value >= _held.Min(x => x.Value) - near && value <= _held.Max(x => x.Value) + near;
    }
}

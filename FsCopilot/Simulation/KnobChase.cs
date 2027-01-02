namespace FsCopilot.Simulation;

// A knob that only takes clicks (the profile's "steps:" on a shared line): the other pilot's value is reached by
// clicking until the aircraft shows it. The next click waits until the last one has been counted, because aircraft
// drop clicks that follow each other too fast.
internal sealed class KnobChase(double step, bool circle, double wait = 0, int gap = KnobChase.Gap)
{
    // The first click waits a moment: the button that belongs to the same change (STD) may be on its way.
    private readonly int _settle = Math.Max(Settle, (int)(wait * 1000));
    internal const int Settle = 150, OffLater = 500, Gap = 100, Quick = 25, Lost = 400, MaxLost = 6, MaxWait = 5000, Rest = 120;

    private readonly object _gate = new();
    private double _target, _distance, _here;
    private bool _active, _counted;
    private long _began, _clicked, _glides;
    private int _lost;

    public bool Active { get { lock (_gate) return _active; } }

    private double Distance(double a) => Between(a, _target);

    // Which way the target is from here: 1 up, -1 down, 0 there. Round a compass, the short way.
    private int Way(double from, double to)
    {
        var d = to - from;
        if (circle) d = ((d + 540) % 360 + 360) % 360 - 180;
        return Math.Sign(d);
    }

    private double Between(double a, double b)
    {
        var d = Math.Abs(a - b);
        return circle ? Math.Min(d % 360, 360 - d % 360) : d;
    }

    // The same setting of this knob: less than half a click apart.
    public bool Same(double a, double b) => Between(a, b) < step / 2;

    // The other pilot has this value now.
    public void Want(double target, double here, long now)
    {
        lock (_gate)
        {
            _target = target;
            _here = here;
            _distance = Distance(here);
            _lost = 0;
            if (_active) return;
            _active = true;
            _counted = true;
            _began = now;
            _clicked = 0;
        }
    }

    /// <summary>
    /// The aircraft's value changed. True: this pilot turned the knob, tell the other one. <paramref name="settled"/> is false
    /// while the knob's mode is off or was just switched on from the other PC: the aircraft picks a value by itself then.
    /// </summary>
    public bool Moved(double here, bool settled = true, long now = 0)
    {
        lock (_gate)
        {
            // A knob that turns faster after many clicks (5 a click, say) can go past the target: our own click
            // did that, not the pilot's hand, and the next click brings it back.
            // Some switches glide to their next position: no click until it rests, or it would go past.
            _glides = Between(_here, here) < step * 0.8 ? now : 0;
            var ours = !_counted && Way(_here, here) == Way(_here, _target);
            _here = here;
            if (!_active) return settled;
            var distance = Distance(here);
            var away = settled && !ours && distance > _distance + step / 2;
            _distance = distance;
            _counted = true;
            _lost = 0;
            if (away) _active = false;   // against our clicks: the pilot's own hand, and the last change wins
            return away;
        }
    }

    public enum Do { Nothing, Click, Reached, GaveUp }

    /// <summary>What to do now. <paramref name="allowed"/> is the profile's "when:" on this PC.</summary>
    public Do Next(bool allowed, long now)
    {
        lock (_gate)
        {
            if (!_active) return Do.Nothing;
            // A light going out: the button that replaces it (CSTR to WPT, AP1 to AP2) does that by itself, pressing both undoes it.
            if (now - _began < _settle + (step == 1 && _target == 0 && _here == 1 ? OffLater : 0)) return Do.Nothing;
            if (!allowed)
            {
                if (now - _began < _settle + MaxWait) return Do.Nothing;
                _active = false;
                return Do.GaveUp;
            }
            if (_glides > 0 && now - _glides < Rest) return Do.Nothing;
            if (Distance(_here) < step / 2) { _active = false; return Do.Reached; }
            if (now - _clicked < gap || !_counted && now - _clicked < Lost) return Do.Nothing;
            if (!_counted && ++_lost >= MaxLost) { _active = false; return Do.GaveUp; }
            _counted = false;
            _clicked = now;
            return Do.Click;
        }
    }

    // The set: had nothing to click: as close as this knob gets.
    public void Stop() { lock (_gate) _active = false; }
}

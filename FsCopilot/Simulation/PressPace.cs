using System.Globalization;

namespace FsCopilot.Simulation;

// A button's press (1) and release (0) come as two values. On a bad connection they can arrive together, and an
// aircraft that looks at the button once a frame would see neither: the key was never pressed.
internal sealed class PressPace
{
    internal const int Apart = 70;
    private readonly object _gate = new();
    private long _last = long.MinValue / 2;

    /// <summary>How long this value has to wait, in ms. 0: apply it now.</summary>
    /// <param name="line">All controls together: what comes after something that waits goes after it, on any control. A guard
    /// that closes must not overtake the button under it.</param>
    public int Wait(object value, long now, Line? line = null)
    {
        lock (line ?? _gate)
        {
            // Something is still waiting: whatever comes after it, waits behind it.
            var at = !IsButton(value) && now >= _last ? now : Math.Max(now, _last + Apart);
            if (line != null)
            {
                if (now < line.Until) at = Math.Max(at, line.Until + 5);
                if (at > now) line.Until = Math.Max(line.Until, at);
            }
            if (at > now || IsButton(value)) _last = at;
            return (int)(at - now);
        }
    }

    internal sealed class Line { public long Until = long.MinValue / 2; }

    private static bool IsButton(object value)
    {
        try { return value is not string && Convert.ToDouble(value, CultureInfo.InvariantCulture) is 0 or 1 or -1; }
        catch (Exception) { return false; }
    }
}

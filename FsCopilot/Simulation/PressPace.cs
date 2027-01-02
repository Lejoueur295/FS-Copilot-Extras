using System.Globalization;

namespace FsCopilot.Simulation;

// A button's press (1) and release (0) come as two values. On a bad connection they can arrive together, and an
// aircraft that looks at the button once a frame would see neither: the key was never pressed.
/// <param name="everyValue">a key that writes the time of its press (ATOM 747): each new value is a press. All such keys
/// together: the aircraft reads the ones of a frame in its own order, and a word comes out mixed up</param>
internal sealed class PressPace(bool everyValue = false)
{
    internal const int Apart = 70, KeysApart = 130;   // 70 is one slow frame: two letters of a CDU swapped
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
            if (everyValue && line != null) at = Math.Max(now, line.Key + KeysApart);
            if (line != null)
            {
                if (now < line.Until) at = Math.Max(at, line.Until + 5);
                if (at > now) line.Until = Math.Max(line.Until, at);
            }
            if (at > now || IsButton(value)) _last = at;
            if (everyValue && line != null) line.Key = at;
            return (int)(at - now);
        }
    }

    internal sealed class Line { public long Until = long.MinValue / 2, Key = long.MinValue / 2; }

    private bool IsButton(object value)
    {
        if (everyValue) return true;
        try { return value is not string && Convert.ToDouble(value, CultureInfo.InvariantCulture) is 0 or 1 or -1; }
        catch (Exception) { return false; }
    }
}

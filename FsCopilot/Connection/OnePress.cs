namespace FsCopilot.Connection;

using System.Globalization;
using System.Text.RegularExpressions;

// Some aircraft (the iFly) have one L: var per panel that takes the number of the press: L:VC_..._trigger_VAL.
// The aircraft reads it once a frame and puts it back to 0. A second number written before that and the first one is
// lost, so each press waits until the aircraft took the one before.
internal sealed class OnePress(Action<string> send, Func<string, IObservable<object>>? watch = null) : IDisposable
{
    internal const int Apart = 60, Lost = 300, Stutter = 2000;
    private readonly ConcurrentDictionary<string, Line> _lines = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Regex Panel = new(@"^\s*(\d+)\s*\(>(L:\w+_trigger_VAL)\s*[,)]", RegexOptions.Compiled);

    private sealed class Line
    {
        public readonly Queue<(int Number, string Press)> Waiting = new();
        public bool Runs;
        public IDisposable? Sub;
        public volatile bool Known;
        private readonly object _gate = new();
        private int _number = -1;
        private bool _there;
        // Written and not taken yet: the aircraft is slow, the press is not lost.
        public bool There { get { lock (_gate) return _taken != null && _there; } }
        private TaskCompletionSource? _taken;

        public Task Next(int number)
        {
            lock (_gate) { _number = number; _there = false; return (_taken = new(TaskCreationOptions.RunContinuationsAsynchronously)).Task; }
        }

        public void Here(object value)
        {
            Known = true;
            int v;
            try { v = Convert.ToInt32(value, CultureInfo.InvariantCulture); } catch (Exception) { return; }
            lock (_gate)
            {
                if (_taken == null) return;
                if (v == _number) _there = true;
                else if (_there) { _taken.TrySetResult(); _taken = null; }
            }
        }
    }

    public static string? Of(string? press) => press != null && Panel.Match(press) is { Success: true } m ? m.Groups[2].Value : null;

    // Something is still on its way to this panel.
    public bool Busy(string? press)
    {
        if (Of(press) is not { } panel || !_lines.TryGetValue(panel, out var line)) return false;
        lock (line.Waiting) return line.Runs;
    }

    /// <summary>False: not such a press, send it as always.</summary>
    public bool Take(string press)
    {
        if (Panel.Match(press) is not { Success: true } m) return false;
        var panel = m.Groups[2].Value;
        var line = _lines.GetOrAdd(panel, _ => new Line());
        lock (line.Waiting)
        {
            line.Waiting.Enqueue((int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), press));
            if (line.Runs) return true;
            line.Runs = true;
            line.Sub ??= watch?.Invoke(panel).Subscribe(line.Here, _ => { });
        }
        _ = Task.Run(() => Run(line));
        return true;
    }

    private async Task Run(Line line)
    {
        for (var i = 0; watch != null && !line.Known && i < 25; i++) await Task.Delay(20);
        while (true)
        {
            (int Number, string Press) next;
            lock (line.Waiting)
                if (!line.Waiting.TryDequeue(out next)) { line.Runs = false; return; }
            var taken = line.Next(next.Number);
            send(next.Press);
            if (!line.Known) { await Task.Delay(Apart); continue; }
            await Task.WhenAny(taken, Task.Delay(Lost));
            if (line.There) await Task.WhenAny(taken, Task.Delay(Stutter));
        }
    }

    public void Dispose() { foreach (var line in _lines.Values) line.Sub?.Dispose(); }
}

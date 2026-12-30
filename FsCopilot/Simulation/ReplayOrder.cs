namespace FsCopilot.Simulation;

using Connection;

/// <summary>
/// The other pilot's gestures on the cockpit displays, replayed one at a time in the order they were made,
/// whichever display each belongs to. The display reports when a gesture has ended and only then the next
/// one goes out, so a click on one display never overtakes typing on another. Tablets keep their own queue.
///
/// A key that could not be pressed is tried again, if it still fails, the rest of that entry is dropped
/// (up to the next click or page key), so half a waypoint is never entered. The same when the click that
/// opens the field could not be made.
/// </summary>
public sealed class ReplayOrder : IDisposable
{
    public const int KeyTries = 3;
    // The keys of A350Keys from here on open a page (ATC, INIT, FPLN...): they aren't part of an entry.
    private const int FirstPageKey = 49;
    private const int KeyButton = 240;
    private static readonly string[] KeyNames = ("0 1 2 3 4 5 6 7 8 9 A B C D E F G H I J K L M N O P Q R S T U V W X Y Z " +
        "SPACE BACKSPACE CLR ENTER ESC UP DOWN LEFT RIGHT PLUS MINUS SLASH DECIMAL " +
        "ATC CL_MENU DEST DIR_TO FPLAN INIT KBD MAILBOX MFD ND NOTEPAD OIS PERF RADNAV SEC SURV").Split(' ');

    public enum Panel { None, NoReports, Reports }

    private sealed class Item(PointerEvent e, long at)
    {
        public readonly PointerEvent Event = e;
        public readonly long At = at;
        public int Tries;
    }

    private readonly object _lock = new();
    private readonly LinkedList<Item> _queue = new();
    private readonly Action<PointerEvent, int, int> _send;      // event, id, how many more for that display
    private readonly Func<string, Panel> _panel;
    private readonly Func<long> _now;
    private readonly Func<int, Action, IDisposable> _later;
    private Item? _current;
    private int _id;
    private IDisposable? _timer;
    private string? _dropping;                                   // why the rest of the entry is dropped
    private long _busyUntil = long.MinValue;
    private bool _disposed;
    private int _ok, _failed, _skipped, _retried;
    private long _longest;

    // The last waiting gesture has ended.
    public event Action? Idle;

    public ReplayOrder(Action<PointerEvent, int, int> send, Func<string, Panel> panel,
        Func<long>? now = null, Func<int, Action, IDisposable>? later = null)
    {
        _send = send;
        _panel = panel;
        _now = now ?? (() => Environment.TickCount64);
        _later = later ?? ((ms, run) => Observable.Timer(TimeSpan.FromMilliseconds(ms)).Subscribe(_ => run()));
    }

    // Other displays that keep their order too: the ones whose pages an Extras file shares.
    public Func<string, bool> Also { get; init; } = _ => false;

    public static bool IsDisplay(string key) =>
        key.StartsWith("DU_A350", StringComparison.Ordinal) || key.StartsWith("DU_A380", StringComparison.Ordinal);

    public static bool IsKey(PointerEvent e) => e.Kind == PointerKind.Press && e.Button is KeyButton + 1 or KeyButton + 2;
    private static bool IsTyped(PointerEvent e) => IsKey(e) && e.HoldMs < FirstPageKey;

    // A gesture is being replayed or waits, or the last one ended less than this long ago.
    public bool Busy(int quietMs = 0)
    {
        lock (_lock) return _current != null || _queue.Count > 0 || _busyUntil != long.MinValue && _now() - _busyUntil < quietMs;
    }

    // How long ago the last gesture ended (0 while one is running), null when there was none.
    public long? SinceReplay()
    {
        lock (_lock) return _current != null || _queue.Count > 0 ? 0 : _busyUntil == long.MinValue ? null : _now() - _busyUntil;
    }

    public void Add(PointerEvent e)
    {
        if (!IsDisplay(e.Key) && !Also(e.Key)) { _send(e, 0, 0); return; }
        Run(() => _queue.AddLast(new Item(e, _now())));
    }

    // Another aircraft or the end of the session: what still waits belongs to neither.
    public void Clear(string why)
    {
        lock (_lock)
        {
            var n = _queue.Count + (_current != null ? 1 : 0);
            if (n > 0) Log.Warning("[Replay] {Count} waiting gesture(s) dropped: {Why}", n, why);
            _queue.Clear();
            _current = null;
            _dropping = null;
            _timer?.Dispose();
            _timer = null;
        }
    }

    /// <summary>The display reports the end of gesture <paramref name="id"/>.</summary>
    public void Done(int id, string result, string page = "", int waited = 0) => Run(() =>
    {
        if (_current is not { } item || id != _id) return;
        _timer?.Dispose();
        _timer = null;

        if (result == "failed" && IsKey(item.Event) && ++item.Tries < KeyTries)
        {
            _retried++;
            Log.Warning("[Replay] {What} failed, trying again ({Try} of {Tries})", Name(item.Event), item.Tries + 1, KeyTries);
            _id++;   // a late report of this try no longer counts
            _timer = _later(1000, () => Run(() => { if (_current == item) Start(item); }));
            return;
        }
        End(item, result, page, waited);
    });

    // Every change goes through here: the change, then whatever can start, then (outside the lock) Idle.
    private void Run(Action change)
    {
        bool idle;
        lock (_lock)
        {
            if (_disposed) return;
            var was = _current != null || _queue.Count > 0;
            change();
            while (_current == null && _queue.First is { } first)
            {
                _queue.RemoveFirst();
                was = true;
                Next(first.Value);
            }
            idle = was && _current == null;
        }
        if (idle) Idle?.Invoke();
    }

    private void Next(Item item)
    {
        if (_dropping != null)
        {
            if (IsTyped(item.Event))
            {
                _skipped++;
                Log.Warning("[Replay] {What} not pressed: {Why}", Name(item.Event), _dropping);
                _busyUntil = _now();
                return;
            }
            _dropping = null;
        }
        _current = item;
        Start(item);
    }

    private void Start(Item item)
    {
        var e = item.Event;
        var id = ++_id;
        switch (_panel(e.Key))
        {
            case Panel.None:
                End(item, "no display", "", 0);
                return;
            case Panel.NoReports:
                // An older bridge: it queues by itself and never says when a gesture has ended.
                _send(e, 0, 0);
                End(item, "sent", "", 0);
                return;
        }
        var path = e.Path.Sum(p => Math.Min((int)p.DtMs, 250));
        // Longer than anything the display does with it (page wait, hold, its own 3 s limit).
        _timer = _later(9000 + e.HoldMs + e.GapMs + path, () => Done(id, "no answer"));
        _send(e, id, _queue.Count(q => q.Event.Key == e.Key));
    }

    private void End(Item item, string result, string page, int waited)
    {
        _current = null;
        _timer?.Dispose();
        _timer = null;
        var now = _now();
        _busyUntil = now;
        var e = item.Event;
        var took = now - item.At;
        _longest = Math.Max(_longest, took);
        var good = result is "ok" or "sent";
        if (good) _ok++; else _failed++;
        var text = $"{Name(e)}: {result}, {took} ms after it arrived" +
                   (waited > 0 ? $", waited {waited} ms for its page" : "") +
                   (page.Length > 0 && e.Extra.Length > 0 && page != e.Extra ? $", this MFD now {page}" : "") +
                   (_queue.Count > 0 ? $", {_queue.Count} waiting" : "");
        if (good) { Log.Information("[Replay] {Text}", text); return; }
        Log.Warning("[Replay] {Text}", text);
        _dropping = $"part of an entry after {Name(e)} ({result})";
    }

    // The MFD (1 or 2) a key was typed on, 0 for anything else.
    public static int TypedOn(PointerEvent e) =>
        !IsTyped(e) ? 0 : e.Extra.StartsWith("m1:", StringComparison.Ordinal) ? 1 : e.Extra.StartsWith("m2:", StringComparison.Ordinal) ? 2 : 0;

    // One line for the log, or null when nothing was replayed since the last one.
    public string? Summary()
    {
        lock (_lock)
        {
            if (_ok + _failed + _skipped + _queue.Count == 0) return null;
            var s = $"{_ok} replayed, {_failed} failed, {_skipped} key(s) dropped, {_retried} retried, longest delay {_longest} ms, {_queue.Count} waiting";
            _ok = _failed = _skipped = _retried = 0;
            _longest = 0;
            return s;
        }
    }

    // The same words in both pilots' logs, with the sender's number, so the two can be compared.
    public static string Name(PointerEvent e)
    {
        var at = $"#{e.Seq} {e.Key} ";
        if (IsKey(e))
            return at + "key " + (e.HoldMs < KeyNames.Length ? KeyNames[e.HoldMs] : e.HoldMs.ToString()) + (e.Button == KeyButton + 1 ? " (captain's)" : " (F/O's)") +
                   (e.Extra.Length > 0 ? " on " + e.Extra : "");
        return FormattableString.Invariant($"{at}{(e.Kind == PointerKind.Drag ? "drag" : "click")} at {e.DownX:0.000},{e.DownY:0.000}") +
               (e.Extra.Length is > 0 and < 40 ? " on " + e.Extra : "");
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            _timer?.Dispose();
            _queue.Clear();
            _current = null;
        }
    }
}

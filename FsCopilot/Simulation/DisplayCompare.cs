using System.Globalization;
using System.IO.Compression;
using System.Reactive.Subjects;
using System.Text;

namespace FsCopilot.Simulation;

// What a compared display shows, on its way to the other PC: small enough for the network, with who touched the
// displays last (see LastActs). It travels as a session field, so versions that don't know it leave it.
internal static class DisplayCompare
{
    public const string Prefix = "displays:";
    private const int Most = 4_000_000;

    public static string Pack(string json, string stamp)
    {
        using var to = new MemoryStream();
        using (var zip = new DeflateStream(to, CompressionLevel.Optimal, true)) zip.Write(Encoding.UTF8.GetBytes(json));
        return stamp + "|" + Convert.ToBase64String(to.ToArray());
    }

    public static (string Json, string Stamp)? Unpack(string value)
    {
        var at = value.IndexOf('|');
        if (at < 1) return null;
        try
        {
            using var zip = new DeflateStream(new MemoryStream(Convert.FromBase64String(value[(at + 1)..])), CompressionMode.Decompress);
            using var to = new MemoryStream();
            var part = new byte[16384];
            for (int n; (n = zip.Read(part)) > 0; to.Write(part, 0, n))
                if (to.Length > Most) return null;
            var json = Encoding.UTF8.GetString(to.ToArray());
            using var _ = System.Text.Json.JsonDocument.Parse(json);
            return (json, value[..at]);
        }
        catch (Exception e) when (e is FormatException or InvalidDataException or System.Text.Json.JsonException) { return null; }
    }
}

// Which pilot was the last to touch the displays, in this session. The pilot in control's app decides and says so
// with what it sends, so a slow connection can't make each PC think the other pilot was last.
internal sealed class LastActs(Func<long>? now = null)
{
    private const long Never = 1_000_000_000;
    private const int Together = 300;   // both at the same moment: the pilot in control counts
    private readonly Func<long> _now = now ?? (() => Environment.TickCount64);
    private readonly Subject<bool> _changed = new();
    private readonly object _lock = new();
    private long _own = long.MinValue, _peer = long.MinValue;
    private int _ownCount, _peerCount;
    private (int Own, int Peer, bool Mine)? _decided;

    public IObservable<bool> Changed => _changed;

    public void Own() { lock (_lock) { _own = _now(); _ownCount++; } _changed.OnNext(true); }
    public void Peer() => _changed.OnNext(false);

    // A session starts: what was touched before it doesn't count.
    public void Start(bool master)
    {
        lock (_lock) { _own = _peer = long.MinValue; _ownCount = _peerCount = 0; _decided = null; }
        _changed.OnNext(master);
    }

    // Goes with what is sent: how long ago, the number of the touch and, from the pilot in control, who was last.
    public string Stamp(bool master)
    {
        lock (_lock)
        {
            var age = _own == long.MinValue ? Never : Math.Min(Never, _now() - _own);
            return FormattableString.Invariant($"{age}.{_ownCount}.{(!master ? 0 : Decide() ? 1 : 2)}.{_peerCount}");
        }
    }

    // True when this pilot was last, seen from what came with the other PC's message.
    public bool Mine(string stamp, bool master)
    {
        var n = stamp.Split('.').Select(x => long.TryParse(x, NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v : -1).ToArray();
        lock (_lock)
        {
            if (n.Length != 4 || n.Any(x => x is < 0 or > Never)) return true;   // nothing is taken over then
            if (n[1] != _peerCount || _peer == long.MinValue)
            {
                _peerCount = (int)n[1];
                _peer = n[0] >= Never ? long.MinValue : _now() - n[0];
            }
            if (master || n[2] == 0) return master ? Decide() : _decided is not { } d || d.Own != _ownCount || d.Mine;
            if (n[3] != _ownCount) return true;   // decided before this pilot's newest touch was known there
            _decided = (_ownCount, _peerCount, n[2] == 2);
            return n[2] == 2;
        }
    }

    private bool Decide()
    {
        if (_decided is { } d && d.Own == _ownCount && d.Peer == _peerCount) return d.Mine;
        var mine = _own == long.MinValue || _peer == long.MinValue
            ? _own != long.MinValue || _peer == long.MinValue
            : _own >= _peer - Together;
        _decided = (_ownCount, _peerCount, mine);
        return mine;
    }
}

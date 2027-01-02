namespace FsCopilot.Simulation;

using System.IO;
using Connection;
using Network;

/// <summary>
/// The A350 dual-input values (each pilot's sidestick, pedals, tiller, toe brakes and heartbeat,
/// L:A350K_CPT_* and L:A350K_FO_*) on a lane of their own. They used to travel with every cockpit
/// switch in one in-order queue, where a burst (a pilot joining, the 30-second check) held them
/// back. Now:
/// <list type="bullet">
/// <item>one small packet with all of this pilot's values, sent as soon as one moves (checked
/// every 15 ms, so up to ~60 a second), and again every 100 ms while nothing moves;</item>
/// <item>unreliable, never resent late: each packet carries a sequence number and anything older
/// than the newest already applied is dropped, because the next packet is newer anyway.</item>
/// </list>
/// Only this PC's own seat is sent, the other seat's values are written as they arrive.
/// The Fenix uses it for the pedals, toe brakes and tiller (its sticks have FenixSidestickCoordinator). There the
/// seats don't matter and may even be the same, so on each PC "CPT" is this pilot and "FO" is everybody else.
/// </summary>
public sealed class FlightControlsLink : IDisposable
{
    public static readonly string[] Axes = ["PITCH", "ROLL", "RUDDER", "TILLER", "LBRAKE", "RBRAKE", "BEAT"];

    // The variables this link carries, which the ordinary shared link leaves alone.
    public static bool Carries(string name) =>
        name.StartsWith("L:A350K_CPT_", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("L:A350K_FO_", StringComparison.OrdinalIgnoreCase);

    private static readonly TimeSpan Check = TimeSpan.FromMilliseconds(15);
    private static readonly TimeSpan Resend = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan Gone = TimeSpan.FromMilliseconds(1500);

    private readonly CompositeDisposable _d = new();
    private readonly SimClient _sim;
    private readonly INetwork _net;
    private readonly Settings _settings;
    private readonly string _self;
    private readonly Crew? _roles;
    private readonly object _gate = new();
    private readonly Dictionary<string, double[]> _local = new()
    {
        ["cpt"] = new double[Axes.Length], ["fo"] = new double[Axes.Length],
    };
    private const int RestartGap = 500;   // packets: about 5 s of sending at the fastest
    private readonly Dictionary<string, uint> _newest = new();   // per sender and seat
    private bool _dirty;
    private volatile bool _a350, _fenix;
    private readonly Dictionary<string, (double[] Values, DateTime At)> _others = new();   // Fenix: per sender
    private uint _seq;
    private DateTime _sentAt = DateTime.MinValue;
    private long _sent, _received, _dropped;

    public FlightControlsLink(SimClient sim, INetwork net, Settings settings, string selfId, Crew? roles = null)
    {
        _roles = roles;
        _sim = sim;
        _net = net;
        _settings = settings;
        _self = selfId;
        net.RegisterPacket<ControlsPacket, ControlsPacket.Codec>();

        _d.Add(sim.Aircraft.WithExtras().Subscribe(a =>
        {
            _fenix = FenixAirbusSupport.IsSupportedAircraft(a);
            _a350 = A350.A350Helper.HasSticks(a);
        }));
        foreach (var (seat, prefix) in new[] { ("cpt", "CPT"), ("fo", "FO") })
            for (var i = 0; i < Axes.Length; i++)
            {
                var k = i;
                var s = seat;
                _d.Add(sim.Stream($"L:A350K_{prefix}_{Axes[k]}", "Number").Subscribe(v =>
                {
                    double d;
                    try { d = Convert.ToDouble(v); } catch { return; }
                    lock (_gate)
                    {
                        if (_local[s][k].Equals(d)) return;
                        _local[s][k] = d;
                        if (s == MySeat) _dirty = true;
                    }
                }));
            }

        _d.Add(net.Stream<ControlsPacket>().Subscribe(OnPacket));
        _d.Add(Observable.Interval(Check, new EventLoopScheduler()).Subscribe(_ => Tick()));
        _d.Add(Observable.Interval(TimeSpan.FromMinutes(1)).Subscribe(_ =>
        {
            if (_sent + _received > 0)
                Log.Information("[Controls] Last minute: {Sent} sent, {Received} applied, {Dropped} late ones dropped", _sent, _received, _dropped);
            _sent = _received = _dropped = 0;
        }));
    }

    private string MySeat => !_fenix && _settings.Seat == "fo" ? "fo" : "cpt";
    // A flight engineer, navigator or radio operator sends no stick and sees both pilots'.
    private bool HasStick => _settings.Role == CrewRole.Pilot && _roles?.May(CrewArea.Yoke) != false;

    // All other pilots' controls as one: moves add up, the hardest brake wins, the newest heartbeat counts.
    internal static double[] AsOne(IReadOnlyList<double[]> others, double[] newest)
    {
        var all = (double[])newest.Clone();
        for (var i = 0; i < Axes.Length - 1; i++)
            all[i] = i >= 4 ? others.Max(o => o[i]) : Math.Clamp(others.Sum(o => o[i]), -1, 1);
        return all;
    }

    private void Tick()
    {
        if (!_a350 && !_fenix || !HasStick) return;
        double[] values;
        var now = DateTime.UtcNow;
        lock (_gate)
        {
            if (!_dirty && now - _sentAt < Resend) return;
            _dirty = false;
            _sentAt = now;
            values = (double[])_local[MySeat].Clone();
        }
        try
        {
            _net.SendAll(new ControlsPacket(_self, MySeat, ++_seq, values), Delivery.Unreliable);
            _sent++;
        }
        catch (Exception e) { Log.Debug("[Controls] Send failed: {Message}", e.Message); }
    }

    private void OnPacket(ControlsPacket p)
    {
        if (p.Peer == _self || !_fenix && HasStick && p.Seat == MySeat || p.Values.Length != Axes.Length) return;
        var key = p.Peer + "|" + p.Seat;
        lock (_gate)
        {
            // Wrap-safe: a packet more than half the number space behind counts as newer (a restart). Only a
            // little behind is a late packet (reordered on the way).
            if (_newest.TryGetValue(key, out var last) && (int)(p.Seq - last) <= 0 && (int)(last - p.Seq) < RestartGap) { _dropped++; return; }
            _newest[key] = p.Seq;
        }
        var (seat, values) = (p.Seat, p.Values);
        if (_fenix)
        {
            var now = DateTime.UtcNow;
            lock (_gate)
            {
                _others[p.Peer] = (values, now);
                foreach (var gone in _others.Where(o => now - o.Value.At > Gone).Select(o => o.Key).ToArray()) _others.Remove(gone);
                (seat, values) = ("fo", AsOne(_others.Values.Select(o => o.Values).ToArray(), values));
            }
        }
        var prefix = seat == "fo" ? "FO" : "CPT";
        for (var i = 0; i < Axes.Length; i++)
        {
            double had;
            lock (_gate) had = _local[seat][i];
            if (had.Equals(values[i])) continue;
            lock (_gate) _local[seat][i] = values[i];
            _sim.SetVar($"L:A350K_{prefix}_{Axes[i]}", "Number", values[i]);
        }
        _received++;
    }

    public void Dispose() => _d.Dispose();
}

public record ControlsPacket(string Peer, string Seat, uint Seq, double[] Values)
{
    public class Codec : IPacketCodec<ControlsPacket>
    {
        public void Encode(ControlsPacket p, BinaryWriter bw)
        {
            bw.Write(p.Peer); bw.Write(p.Seat); bw.Write(p.Seq);
            bw.Write((byte)p.Values.Length);
            foreach (var v in p.Values) bw.Write(v);
        }

        public ControlsPacket Decode(BinaryReader br)
        {
            var peer = br.ReadString();
            var seat = br.ReadString();
            var seq = br.ReadUInt32();
            var n = br.ReadByte();
            var values = new double[n];
            for (var i = 0; i < n; i++) values[i] = br.ReadDouble();
            return new ControlsPacket(peer, seat, seq, values);
        }
    }
}

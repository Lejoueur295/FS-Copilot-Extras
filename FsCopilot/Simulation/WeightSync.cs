namespace FsCopilot.Simulation;

using System.IO;
using Connection;
using Network;

// Payload weights of the Fenix, A350 and A380: one way, from the PC that made the session (the host) to the
// others. Boarding, GSX's or the aircraft's own, runs at its own pace on each PC, and every step sent across put
// the other one back.
public sealed class WeightSync : IDisposable
{
    private const int Stations = 16;
    private const double Tolerance = 0.5;    // pounds, the sim's own rounding moves them by thousandths
    internal const double ClientMay = 100 / 0.45359237;    // 100 kg in pounds
    // Without a boarding signal, a change that goes on for longer than this is boarding, not a hand.
    internal static readonly TimeSpan ByHand = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Repeat = TimeSpan.FromSeconds(30);

    private readonly SimClient _sim;
    private readonly INetwork _net;
    private readonly EnvironmentSync _env;
    private readonly Loading _loading;
    private readonly CompositeDisposable _d = new();
    private readonly Lock _lock = new();
    private readonly double?[] _here = new double?[Stations + 1];
    private readonly double?[] _still = new double?[Stations + 1];     // the value a change is measured from
    private readonly double?[] _written = new double?[Stations + 1];
    private readonly Balance _balance = new();
    private double[]? _host;
    private double[]? _agreed;               // client: the host's weights when both last matched
    private bool _boarded;                   // client: boarding ran since the first change
    private DateTime _firstChange = DateTime.MinValue;
    private DateTime _changedAt = DateTime.MinValue, _sentAt = DateTime.MinValue, _writtenAt = DateTime.MinValue;
    private bool _send, _handles;

    public WeightSync(SimClient sim, INetwork net, EnvironmentSync env)
    {
        _sim = sim;
        _net = net;
        _env = env;
        _loading = new Loading(sim);
        _d.Add(_loading);
        net.RegisterPacket<HostWeights, HostWeights.Codec>();
        net.RegisterPacket<ClientWeights, ClientWeights.Codec>();

        _d.Add(sim.Aircraft.Subscribe(OnAircraft));
        for (var i = 1; i <= Stations; i++)
        {
            var station = i;
            _d.Add(sim.Stream($"A:PAYLOAD STATION WEIGHT:{station}", "Pounds").Subscribe(v => OnWeight(station, Convert.ToDouble(v))));
        }
        _d.Add(env.SessionReady.Subscribe(_ => { lock (_lock) { _send = true; _balance.Clear(); } }));
        _d.Add(net.Stream<HostWeights>().Where(_ => !_env.IsHost).Subscribe(w => { lock (_lock) { _host = w.Pounds; _writtenAt = DateTime.MinValue; } }));
        _d.Add(net.Stream<ClientWeights>().Where(_ => _env.IsHost).Subscribe(w => FromClient(w.Pounds)));
        _d.Add(Observable.Interval(TimeSpan.FromSeconds(1)).Subscribe(_ =>
        {
            try { Tick(); }
            catch (Exception e) { Log.Error(e, "[Weights] Error"); }
        }));
    }

    // The aircraft whose weights travel here, and not with the cockpit's other values.
    internal static bool Handles(string? aircraft) =>
        !string.IsNullOrEmpty(aircraft) && (FenixAirbusSupport.HasWeights(aircraft) || ExtraAircraft.For(aircraft)?.Weights == true);

    internal static bool IsWeight(string name) => name.StartsWith("A:PAYLOAD STATION WEIGHT", StringComparison.OrdinalIgnoreCase);

    private void OnAircraft(string aircraft)
    {
        lock (_lock)
        {
            _handles = Handles(aircraft);
            // A weight can come before the aircraft's name, and comes only once: cleared, it stayed unknown until it changed.
            _here.CopyTo(_still, 0); Array.Clear(_written); _balance.Clear();
            _changedAt = _writtenAt = _firstChange = DateTime.MinValue;
            _agreed = _host = null;
            _boarded = false;
            _send = true;
        }
    }

    private void OnWeight(int station, double pounds)
    {
        lock (_lock)
        {
            _here[station] = pounds;
            if (_still[station] is not { } still) { _still[station] = pounds; return; }   // where the aircraft starts
            if (Math.Abs(still - pounds) < Tolerance) return;
            _still[station] = pounds;
            if (_written[station] is { } written && Math.Abs(written - pounds) < Tolerance) return;   // the host's own, arriving
            _changedAt = DateTime.UtcNow;
            if (_firstChange == DateTime.MinValue) _firstChange = _changedAt;
            _send = true;
        }
    }

    // Host: a client's change of more than 100 kg. Not while this PC is boarding, whose result counts.
    private void FromClient(double[] pounds)
    {
        lock (_lock)
        {
            if (!_handles || !_loading.Finished(_changedAt))
            {
                Log.Information("[Weights] The client's weights not taken: boarding here");
                return;
            }
            Log.Information("[Weights] Taken from the client: {Weights}", Show(pounds.Select(x => (double?)x)));
            Write(pounds);
            _sentAt = DateTime.UtcNow - Repeat + TimeSpan.FromSeconds(3);   // back to the client once the sim has them
        }
    }

    private int[] Write(double[] pounds)
    {
        var different = Enumerable.Range(1, Stations).Where(i => i < pounds.Length && Differs(_here[i], pounds[i]) && !_balance.Own(i)).ToArray();
        foreach (var i in different)
        {
            if (_balance.Writing(i, _here[i]!.Value, pounds[i])) { Log.Information("[Weights] Station {Station} is left to the aircraft: it puts its own weight back", i); continue; }
            _written[i] = pounds[i];
            _sim.SetVar($"A:PAYLOAD STATION WEIGHT:{i}", "Pounds", pounds[i]);
        }
        return different;
    }

    private void Tick()
    {
        lock (_lock)
        {
            if (_firstChange != DateTime.MinValue && _loading.Busy) _boarded = true;
            if (!_handles || _env.PeerCount == 0 || !_loading.Finished(_changedAt)) return;
            var now = DateTime.UtcNow;
            if (_env.IsHost)
            {
                _host = null;
                if (!_send && now - _sentAt < Repeat || _here.All(x => x is null)) return;
                if (_send) Log.Information("[Weights] Sent to the other pilot: {Weights}", Show(_here));
                _send = false;
                _sentAt = now;
                _net.SendAll(new HostWeights(_here.Select(x => x ?? -1).ToArray()));
                return;
            }

            if (_host is not { } host) return;
            if (_firstChange != DateTime.MinValue)
            {
                var byHand = !_boarded && (_loading.Signalled || _changedAt - _firstChange <= ByHand);
                _firstChange = DateTime.MinValue;
                _boarded = false;
                // A host that changed its own since then has the last word.
                if (byHand && _agreed is { } agreed && agreed.SequenceEqual(host) && GoesToHost(_here, agreed))
                {
                    Log.Information("[Weights] Changed here by more than 100 kg, sent to the host: {Weights}", Show(_here));
                    _writtenAt = now;   // time for the host to answer with them
                    _net.SendAll(new ClientWeights(_here.Select(x => x ?? -1).ToArray()));
                    return;
                }
            }
            if (!Enumerable.Range(1, Stations).Any(i => i < host.Length && Differs(_here[i], host[i]) && !_balance.Own(i))) { _agreed = host; return; }
            if (now - _writtenAt < Repeat) return;
            _writtenAt = now;   // an aircraft that puts its own back is asked again only every 30 seconds
            var different = Write(host);
            if (different.All(_balance.Own)) return;
            Log.Information("[Weights] Taken from the host, stations {Stations}: {Weights}", different, Show(host.Select(x => (double?)x)));
            _env.Write(EnvironmentSync.SyncLevel.Info, "Matched the payload to the host's");
        }
    }

    // Weights an aircraft moves by itself. In the Fenix the water tank empties and the waste tank fills during the
    // flight, and it puts them back within a second.
    internal sealed class Balance
    {
        private const double Near = 5; private const int Times = 3;
        private readonly Dictionary<int, (double Before, double Written, int Back)> _seen = new();
        public bool Own(int station) => _seen.TryGetValue(station, out var s) && s.Back >= Times;
        // Before each write. True: this station went back to its own weight three times, it isn't written again.
        public bool Writing(int station, double here, double pounds)
        {
            var back = _seen.TryGetValue(station, out var s) && Math.Abs(here - s.Before) < Near && Math.Abs(here - s.Written) >= Tolerance ? s.Back + 1 : 0;
            _seen[station] = (here, pounds, back);
            return back >= Times;
        }
        public void Clear() => _seen.Clear();
    }

    internal static bool Differs(double? here, double host) => here is { } h && host >= 0 && Math.Abs(h - host) >= Tolerance;

    // The total moved by more than 100 kg.
    internal static bool GoesToHost(double?[] here, double[] agreed) =>
        Math.Abs(Enumerable.Range(1, Math.Min(here.Length, agreed.Length) - 1)
            .Where(i => here[i] is not null && agreed[i] >= 0).Sum(i => here[i]!.Value - agreed[i])) > ClientMay;

    private static string Show(IEnumerable<double?> all) => string.Join(" ", all.Skip(1).Select(x => x is { } v && v >= 0 ? v.ToString("0") : "-"));

    public void Dispose() => _d.Dispose();

    private record HostWeights(double[] Pounds) : IFromHost
    {
        public class Codec : IPacketCodec<HostWeights>
        {
            public void Encode(HostWeights packet, BinaryWriter bw)
            {
                bw.Write((byte)packet.Pounds.Length);
                foreach (var p in packet.Pounds) bw.Write(p);
            }

            public HostWeights Decode(BinaryReader br)
            {
                var pounds = new double[br.ReadByte()];
                for (var i = 0; i < pounds.Length; i++) pounds[i] = br.ReadDouble();
                return new(pounds);
            }
        }
    }

    private record ClientWeights(double[] Pounds)
    {
        public class Codec : IPacketCodec<ClientWeights>
        {
            public void Encode(ClientWeights packet, BinaryWriter bw)
            {
                bw.Write((byte)packet.Pounds.Length);
                foreach (var p in packet.Pounds) bw.Write(p);
            }

            public ClientWeights Decode(BinaryReader br)
            {
                var pounds = new double[br.ReadByte()];
                for (var i = 0; i < pounds.Length; i++) pounds[i] = br.ReadDouble();
                return new(pounds);
            }
        }
    }
}

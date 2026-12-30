namespace FsCopilot.Simulation;

using System.Net.Http;
using System.Text;
using System.Text.Json;
using Connection;

// Whether the aircraft is being boarded or deboarded, by GSX or by the aircraft itself.
internal sealed class Loading : IDisposable
{
    // The Fenix and GSX say when boarding is finished: this only waits for the last step.
    public static readonly TimeSpan Quiet = TimeSpan.FromSeconds(20);
    // No signal seen for this change (the A380, a hand change): still for a minute is finished.
    public static readonly TimeSpan QuietUnknown = TimeSpan.FromSeconds(60);

    // The A350 says it's loading, but nothing moves any more: cancelled, the signal isn't believed.
    public static readonly TimeSpan Stuck = TimeSpan.FromMinutes(10);
    // The last weight may be seen a little after the aircraft says it has finished.
    private static readonly TimeSpan Late = TimeSpan.FromSeconds(10);

    private const string Body = """{"query":"{ dataRef { a: dataRef(name:\"fenix.efb.boardingStatus\"){value} b: dataRef(name:\"fenix.efb.deboardingStatus\"){value} } }"}""";

    private readonly CompositeDisposable _d = new();
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(3) };
    private volatile int _gsxBoarding, _gsxDeboarding;
    private volatile bool _fenix, _fenixBusy, _fenixKnown;
    // An aircraft's own loading, from the variable its file in Extras\ names (the A350's INI_IS_LOADING).
    private sealed class Own { public volatile bool Busy; public long Since, Ended; }   // ticks: when it started and finished
    private readonly Dictionary<string, Own> _signals = new(StringComparer.OrdinalIgnoreCase);
    private volatile Own? _own;              // the loaded aircraft's
    private int _asking;

    public Loading(SimClient sim)
    {
        // Watched before the aircraft is known, and for good: the value may come first.
        void Watch()
        {
            foreach (var name in ExtraAircraft.All.Select(a => a.Boarding).OfType<string>())
            {
                var own = new Own();
                lock (_signals) if (!_signals.TryAdd(name, own)) continue;
                _d.Add(sim.Stream(name, "Number").Subscribe(v => OnOwn(own, Convert.ToDouble(v) > 0.5)));
            }
        }
        Watch();
        ExtraAircraft.Changed += Watch;
        _d.Add(Disposable.Create(() => ExtraAircraft.Changed -= Watch));
        _d.Add(sim.Aircraft.Subscribe(a =>
        {
            _fenix = FenixAirbusSupport.IsSupportedAircraft(a);
            _fenixBusy = _fenixKnown = false;
            if (Signal(a) is { } own) Interlocked.Exchange(ref own.Ended, 0);
        }));
        _d.Add(sim.Aircraft.WithExtras().Subscribe(a => _own = Signal(a)));
        _d.Add(sim.Stream("L:FSDT_GSX_BOARDING_STATE", "Number").Subscribe(v => _gsxBoarding = Convert.ToInt32(v)));
        _d.Add(sim.Stream("L:FSDT_GSX_DEBOARDING_STATE", "Number").Subscribe(v => _gsxDeboarding = Convert.ToInt32(v)));
        _d.Add(Observable.Interval(TimeSpan.FromSeconds(3)).Where(_ => _fenix).Subscribe(_ => Ask()));
    }

    private Own? Signal(string aircraft)
    {
        if (ExtraAircraft.For(aircraft)?.Boarding is not { } name) return null;
        lock (_signals) return _signals.GetValueOrDefault(name);
    }

    // GSX service state 5: being performed.
    public bool Busy => _gsxBoarding == 5 || _gsxDeboarding == 5 || _fenix && _fenixBusy || _own is { Busy: true };

    // Whether this aircraft tells when its own boarding runs.
    public bool Signalled => _fenix && _fenixKnown;

    public bool Finished(DateTime changed)
    {
        var now = DateTime.UtcNow;
        var signal = _own;
        var ended = new DateTime(signal is null ? 0 : Interlocked.Read(ref signal.Ended), DateTimeKind.Utc);
        var since = new DateTime(signal is null ? 0 : Interlocked.Read(ref signal.Since), DateTimeKind.Utc);
        var own = signal is { Busy: true };
        var stuck = own && IsStuck(now - changed, now - since);
        return Settled(now - changed, _gsxBoarding == 5 || _gsxDeboarding == 5 || _fenix && _fenixBusy || own && !stuck,
            Signalled || signal is not null && !own && Covers(ended, changed));
    }

    internal static bool IsStuck(TimeSpan sinceChange, TimeSpan sinceStart) => sinceChange >= Stuck && sinceStart >= Stuck;

    // The aircraft's "finished" belongs to this change, not to an earlier loading.
    internal static bool Covers(DateTime ended, DateTime changed) => ended != DateTime.MinValue && changed <= ended + Late;

    private void OnOwn(Own own, bool busy)
    {
        // Kept for any aircraft: the value may come before the aircraft is known. Only the one loaded counts.
        if (busy == own.Busy) return;
        Interlocked.Exchange(ref busy ? ref own.Since : ref own.Ended, DateTime.UtcNow.Ticks);
        own.Busy = busy;
        if (_own == own) Log.Information("[Loading] The aircraft's own loading {State}", busy ? "running: weights wait" : "finished");
    }

    internal static bool Settled(TimeSpan sinceChange, bool busy, bool signalled) => !busy && sinceChange >= (signalled ? Quiet : QuietUnknown);

    // The Fenix tablet's boarding status, from its service on this PC (read only).
    private async void Ask()
    {
        if (Interlocked.Exchange(ref _asking, 1) == 1) return;
        try
        {
            using var content = new StringContent(Body, Encoding.UTF8, "application/json");
            using var reply = await _http.PostAsync("http://127.0.0.1:8083/graphql", content).ConfigureAwait(false);
            var busy = InProgress(await reply.Content.ReadAsStringAsync().ConfigureAwait(false));
            if (busy != _fenixBusy) Log.Information("[Loading] Fenix boarding {State}", busy ? "running: weights wait" : "finished");
            _fenixBusy = busy;
            _fenixKnown = true;
        }
        catch (Exception)
        {
            // Not running (yet): the longer wait applies.
            _fenixBusy = _fenixKnown = false;
        }
        finally { Volatile.Write(ref _asking, 0); }
    }

    internal static bool InProgress(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("data").GetProperty("dataRef").EnumerateObject()
            .Any(p => p.Value.ValueKind == JsonValueKind.Object && p.Value.GetProperty("value").ToString() == "inProg");
    }

    public void Dispose()
    {
        _d.Dispose();
        _http.Dispose();
    }
}

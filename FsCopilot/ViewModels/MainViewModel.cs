namespace FsCopilot.ViewModels;

using System.Collections.ObjectModel;
using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;
using System.Reactive.Linq;
using Accessibility;
using Avalonia.Media;
using Connection;
using Network;
using ReactiveUI;
using Simulation;

public class MainViewModel : ReactiveObject, IDisposable
{
    private readonly CompositeDisposable _d = new();

    private string _aircraft = string.Empty;
    private string _connectionCode = string.Empty;
    private bool _isBusy;
    private bool _connected;
    private bool _showTakeControl;
    private readonly Crew _roles;
    private bool _newProfileAvailable;
    private string _selfId = string.Empty;
    private string? _holder;
    private string? _holderToAnnounce;
    private DateTime _holderSince;
    private string _lastSpokenError = string.Empty;
    private bool _greeted;
    private DateTime _leftAt = DateTime.MinValue;
    private string _notes = string.Empty;
    private string _syncRole = "Host";
    private string _bridgeVersion = "unknown";
    private ViewErrors _errors = ViewErrors.None;

    private string Aircraft
    {
        set
        {
            _aircraft = value;
            this.RaisePropertyChanged(nameof(ErrorMessage));
            this.RaisePropertyChanged(nameof(FenixAircraftLoaded));
        }
    }

    public bool FenixAircraftLoaded => FenixAirbusSupport.IsSupportedAircraft(_aircraft);

    private ViewErrors Errors
    {
        get => _errors;
        set
        {
            _errors = value;
            this.RaisePropertyChanged(nameof(ErrorMessage));
            SpeakError();
        }
    }

    /// <summary>A new problem is spoken once; the same one is not repeated while it lasts.</summary>
    private void SpeakError()
    {
        // Until the window has said its opening line, a problem waits to be said with it.
        if (!_greeted) return;
        var message = ErrorMessage;
        if (message == _lastSpokenError) return;
        _lastSpokenError = message;
        if (!string.IsNullOrEmpty(message)) Announcer.Say(message);
    }

    public bool IsBusy
    {
        get => _isBusy;
        set
        {
            this.RaiseAndSetIfChanged(ref _isBusy, value);
            this.RaisePropertyChanged(nameof(ShowWait));
        }
    }

    // ---- Joining and being joined ----
    private bool _waitingToJoin;
    /// <summary>The other pilot was asked, and hasn't answered yet.</summary>
    public bool WaitingToJoin
    {
        get => _waitingToJoin;
        private set
        {
            this.RaiseAndSetIfChanged(ref _waitingToJoin, value);
            this.RaisePropertyChanged(nameof(ShowWait));
            OverlayChanged();
        }
    }

    // A minute is too long for an hourglass.
    public bool ShowWait => IsBusy && !WaitingToJoin;

    private JoinRequest? _asking;
    public bool SomeoneAsks => _asking is not null;
    public string JoinQuestion => _asking is null ? string.Empty
        : $"{(_asking.Name.Length > 0 ? _asking.Name : "A pilot")} ({_asking.Peer}) wants to join";

    internal void Ask(JoinRequest? request)
    {
        if (request == _asking) return;
        var news = request is not null && request.Peer != _asking?.Peer;
        _asking = request;
        this.RaisePropertyChanged(nameof(SomeoneAsks));
        this.RaisePropertyChanged(nameof(JoinQuestion));
        if (!news) return;
        UiSounds.Play("connect");
        Announcer.Say($"{JoinQuestion}. Accept or refuse.");
    }

    public ReactiveCommand<Unit, Unit> AcceptJoinCommand { get; }
    public ReactiveCommand<Unit, Unit> RefuseJoinCommand { get; }
    public ReactiveCommand<Unit, Unit> CancelJoinCommand { get; }

    public bool Connected
    {
        get => _connected;
        set => this.RaiseAndSetIfChanged(ref _connected, value);
    }

    public bool ShowTakeControl
    {
        get => _showTakeControl;
        set
        {
            this.RaiseAndSetIfChanged(ref _showTakeControl, value);
            this.RaisePropertyChanged(nameof(CanTakeControl));
        }
    }

    public bool CanTakeControl => ShowTakeControl && !IsPassenger;

    // ---- Passengers ----
    private bool _isPassenger;
    /// <summary>This PC is on board with a passenger code.</summary>
    public bool IsPassenger
    {
        get => _isPassenger;
        private set
        {
            this.RaiseAndSetIfChanged(ref _isPassenger, value);
            this.RaisePropertyChanged(nameof(IsGuest));
            this.RaisePropertyChanged(nameof(PassengerNote));
            this.RaisePropertyChanged(nameof(CanTakeControl));
            this.RaisePropertyChanged(nameof(CanRide));
            this.RaisePropertyChanged(nameof(ControlStatus));
            OverlayChanged();
        }
    }

    /// <summary>With a passenger code, so there's no seat to pick.</summary>
    public bool IsGuest => IsPassenger && _crew?.IsGuest == true;

    public string PassengerNote => IsGuest
        ? "You are a passenger: you see everything, but the cockpit isn't yours. Leave to fly yourself."
        : "You are a passenger for now. Pick a seat to fly again.";

    private (bool Host, bool Asks) _rule = (true, false);
    /// <summary>Who can join as a pilot is the host's choice.</summary>
    public bool PicksWhoJoins => _rule.Host;
    public string WhoJoinsNote => _rule.Host
        ? "Passengers don't need accepting: their code is enough."
        : $"Only the host can change this. Now: {(_rule.Asks ? "only pilots the host accepts" : "anyone with a code")}.";

    private CrewNetwork? _crew;
    private MasterSwitch? _control;

    /// <summary>Somebody else has to be there to fly.</summary>
    public bool CanRide => !IsGuest && (IsPassenger || Connections.Any(c => !c.IsPassenger));

    /// <summary>From the cockpit to a passenger seat, or back. Control goes to another pilot first.</summary>
    public bool Ride(bool on)
    {
        if (_crew is null || _crew.IsGuest) return false;
        if (on == _crew.Riding) return true;
        if (on)
        {
            // To somebody who may fly, if there is one.
            if (Connections.Where(c => !c.IsPassenger).MaxBy(c => _roles.Has(c.PeerId, CrewArea.Yoke)) is not { } pilot) return false;
            _control?.GiveTo(pilot.PeerId);
            _roles.StandUp();
        }
        _crew.Riding = on;
        IsPassenger = _crew.IsPassenger;
        Announcer.Say(on ? "You are a passenger now." : "You are a pilot again.");
        return true;
    }

    private bool? _hasEngineer;
    /// <summary>The loaded aircraft has a flight engineer. Null: none is loaded.</summary>
    public bool? HasEngineer
    {
        get => _hasEngineer;
        private set => this.RaiseAndSetIfChanged(ref _hasEngineer, value);
    }

    // By the name of the profile.
    private static readonly string[] WithEngineer = ["DC-6", "727", "L1011", "B707", "TU154", "Yak40", "latecoere_631"];

    internal static bool HasFlightEngineer(string profile) =>
        WithEngineer.Any(n => profile.Contains(n, StringComparison.OrdinalIgnoreCase));

    private bool _passengersAllowed;
    /// <summary>Off when the app starts. Off or a new code sends off whoever is on board with the old one.</summary>
    public bool PassengersAllowed
    {
        get => _passengersAllowed;
        set => this.RaiseAndSetIfChanged(ref _passengersAllowed, value);
    }

    private string _passengerJoinCode = string.Empty;
    public string PassengerJoinCode
    {
        get => _passengerJoinCode;
        private set => this.RaiseAndSetIfChanged(ref _passengerJoinCode, value);
    }

    // No codes in IP direct mode, so no passengers either.
    public bool PassengersPossible => !IsDirectMode;

    public string ConnectionCode
    {
        get => _connectionCode;
        set => this.RaiseAndSetIfChanged(ref _connectionCode, value);
    }

    public bool NewProfileAvailable
    {
        get => _newProfileAvailable;
        set
        {
            if (value && !_newProfileAvailable)
                Announcer.Say("Newer profile available.");
            this.RaiseAndSetIfChanged(ref _newProfileAvailable, value);
        }
    }

    /// <summary>Who flies the aircraft, by name: the Take Control button alone does not say.</summary>
    public string ControlStatus => _holder == _selfId ? "You have control" : $"{HolderName()} has control";

    // ---- Overlay ----
    public string OverlayControl => Connected ? ControlStatus : WaitingToJoin ? "Waiting to be let in" : "Not connected";

    // Worst link of the session, that's the one that shows.
    public string OverlayLink => Connections.Count == 0 ? "No other pilot"
        : $"{Links.Max(c => c.Ping)} ms, {Links.Max(c => c.PacketLoss):F1}% loss";

    // A passenger's bad connection is their own problem.
    private IEnumerable<ConnectionItem> Links =>
        Connections.Any(c => !c.IsPassenger) ? Connections.Where(c => !c.IsPassenger) : Connections;

    public bool OverlayCanTake => Connected && CanTakeControl;

    public IBrush OverlayBrush => !Connected ? Brushes.Gray
        : Links.Max(c => c.QualityLevel) switch { <= 2 => GoodBrush, 3 => WarningBrush, _ => ErrorBrush };

    private void OverlayChanged()
    {
        this.RaisePropertyChanged(nameof(OverlayControl));
        this.RaisePropertyChanged(nameof(OverlayLink));
        this.RaisePropertyChanged(nameof(OverlayCanTake));
        this.RaisePropertyChanged(nameof(OverlayBrush));
    }

    public string ClientCodeDescription => $"Your code: {Spell(PeerId)}";

    /// <summary>The window's first words: the app, your code, and any problem there is now.</summary>
    public string OpeningLine()
    {
        _greeted = true;
        _lastSpokenError = ErrorMessage;
        var problem = string.IsNullOrEmpty(ErrorMessage) ? string.Empty : " " + ErrorMessage;
        var direct = IsDirectMode ? $" IP direct mode. {ListenInfo}." : string.Empty;
        return $"FS Copilot {Version}. {ClientCodeDescription}.{direct}{problem}";
    }

    // ---- IP direct mode (GrainLin-0507) ------------------------------------------------------

    /// <summary>No server: the join box takes the partner's IP address instead of a code.</summary>
    public bool IsDirectMode { get; }

    /// <summary>What the join box asks for, which is also its name for a screen reader.</summary>
    public string ConnectionHint => IsDirectMode ? "Partner IP to join" : "Code to join";

    /// <summary>A pilot's code is 8 characters, a passenger's 10; an address can be longer.</summary>
    public int CodeMaxLength => IsDirectMode ? 64 : PassengerCode.Length;

    /// <summary>Where the partner should point: this machine's addresses and the listening port.</summary>
    public string ListenInfo { get; } = string.Empty;

    public string NetworkNote => IsDirectMode
        ? "IP direct: no server is used. Give your partner one of your IP addresses."
        : "Check that everyone is listed under Onboard.";

    private bool _firewallReady = true;
    public bool FirewallReady
    {
        get => _firewallReady;
        private set
        {
            this.RaiseAndSetIfChanged(ref _firewallReady, value);
            this.RaisePropertyChanged(nameof(FirewallWarning));
        }
    }

    private string _firewallStatus = string.Empty;
    public string FirewallStatus
    {
        get => _firewallStatus;
        private set => this.RaiseAndSetIfChanged(ref _firewallStatus, value);
    }

    public bool FirewallWarning => IsDirectMode && !FirewallReady;

    public ReactiveCommand<Unit, Unit> FixFirewallCommand { get; }

    /// <summary>
    /// Direct mode needs an inbound UDP rule. Checked in the background: adding it raises a UAC
    /// prompt, and waiting for it must not hold the window. FSCOPILOT_SKIP_FIREWALL=1 skips it.
    /// </summary>
    private async Task CheckFirewallAsync(int port, bool announce)
    {
        if (Environment.GetEnvironmentVariable("FSCOPILOT_SKIP_FIREWALL") is "1")
        {
            FirewallStatus = "Automatic firewall setup skipped (FSCOPILOT_SKIP_FIREWALL=1)";
            FirewallReady = false;
            return;
        }
        var state = await Task.Run(() => Firewall.Ensure(port)).ConfigureAwait(true);
        FirewallStatus = state.Status;
        FirewallReady = state.Ready;
        Log.Information("[Firewall] {Ready} {Status}", state.Ready, state.Status);
        if (announce || !state.Ready) Announcer.Say(state.Status);
    }

    /// <summary>A code is spelled letter by letter; an address is read as it is.</summary>
    private string SayTarget(string target) => IsDirectMode ? target : Spell(target);

    private string Somebody => IsPassenger ? "The pilot" : "Your co-pilot";

    /// <summary>The holder's name, or "Your co-pilot" until it is known (or for an older build).</summary>
    private string HolderName()
    {
        var name = _holder is null ? null : Connections.FirstOrDefault(c => c.PeerId == _holder)?.Name;
        return string.IsNullOrEmpty(name) || name == "Unknown" ? Somebody : name;
    }

    /// <summary>
    /// Says who has control once there is a session to say it in and, for another pilot, once
    /// their name has arrived (or four seconds have passed).
    /// </summary>
    private void AnnounceHolder()
    {
        if (_holderToAnnounce is null || _holderToAnnounce != _holder) return;
        // Leaving hands you the controls; after "Left the session" that is no news.
        if (DateTime.UtcNow - _leftAt < TimeSpan.FromSeconds(3)) { _holderToAnnounce = null; return; }
        // After the arrival, not before it: wait while a pilot's joining is still unannounced.
        if (!Connected || Connections.Any(c => !c.Announced)) return;
        var other = _holder != _selfId;
        if (other && HolderName() == Somebody && DateTime.UtcNow - _holderSince < TimeSpan.FromSeconds(4)) return;
        _holderToAnnounce = null;
        Announcer.Say(ControlStatus + ".");
    }

    /// <summary>Pilot instructions from the "notes" section of the loaded aircraft profile.</summary>
    public string Notes
    {
        get => _notes;
        private set
        {
            // A sighted pilot sees the card appear; say so, and the reader finds it under its heading.
            if (!string.IsNullOrEmpty(value) && value != _notes) Announcer.Say("Profile notes available.");
            this.RaiseAndSetIfChanged(ref _notes, value);
        }
    }

    public string SyncRole
    {
        get => _syncRole;
        set => this.RaiseAndSetIfChanged(ref _syncRole, value);
    }

    public string PeerId { get; init; }
    public string ClientName { get; init; }

    public string Version => App.Version;
    public string ErrorMessage =>
        _errors.HasFlag(ViewErrors.OwnCode) ? "That's your own code. Enter your co-pilot's." :
        _errors.HasFlag(ViewErrors.PassengerRefused) ? "You left the flight: the pilot doesn't take passengers with this code any more." :
        _errors.HasFlag(ViewErrors.OldCode) ? "That passenger code doesn't work any more. Ask the pilot for the new one." :
        _errors.HasFlag(ViewErrors.NotLetIn) ? "The other pilot didn't let you in." :
        _errors.HasFlag(ViewErrors.NotHost) ? "Only the host lets pilots in to this flight. Join with the host's code." :
        _errors.HasFlag(ViewErrors.NoAnswer) ? "The other pilot didn't answer. Ask them to look at FS Copilot, then join again." :
        _errors.HasFlag(ViewErrors.IdTaken) ? "Another FS Copilot is connected with your peer ID. Make a new ID in Settings, on one of the two PCs." :
        _errors.HasFlag(ViewErrors.Failed) ? "Failed to connect." :
        _errors.HasFlag(ViewErrors.NotRunning) ? "Microsoft Flight Simulator is not running!" :
        _errors.HasFlag(ViewErrors.NotLoadedBridge) ? "Bridge package is not loaded. Check your Community folder." :
        _errors.HasFlag(ViewErrors.BridgeMismatch) ? $"Bridge version mismatch: the sim loaded bridge {_bridgeVersion}, this app needs {SimClient.WasmVersion}. Restart the sim after the app has installed its bridge." :
        _errors.HasFlag(ViewErrors.NotSupported) ? $"No profile available for the {_aircraft}." :
        _errors.HasFlag(ViewErrors.Rejected) ? $"Your co-pilot runs a different FS Copilot build: you both need the same copy (this one is build {Simulation.CrewCheck.Build})." :
        _errors.HasFlag(ViewErrors.Conflict) ? "Conflict detected with YourControls package." :
        _errors.HasFlag(ViewErrors.PanelChannel) ? "Panel channel unavailable - ports 9020-9024 are in use." :
        string.Empty;

    public ObservableCollection<ConnectionItem> Connections { get; set; } = [];
    public ReactiveCommand<Unit, Unit> CopyCodeCommand { get; }

    /// <summary>Raised by <see cref="CopyCodeCommand"/>; the window owns the clipboard.</summary>
    public event Func<string, Task>? CopyRequested;
    public ShareViewModel Share { get; }
    public FenixViewModel Fenix { get; }
    // Whoever pressed Join is the guest, the other one made the session. A lost connection keeps it.
    private volatile bool _joined;
    public ObservableCollection<SyncLogItem> SyncLog { get; } = [];
    public ReactiveCommand<Unit, Unit> JoinCommand { get; }
    public ReactiveCommand<Unit, Unit> LeaveCommand { get; }
    public ReactiveCommand<Unit, Unit> TakeControlCommand { get; }
    public ReactiveCommand<Unit, Unit> NewPassengerCodeCommand { get; }
    public ReactiveCommand<Unit, Unit> CopyPassengerCodeCommand { get; }
    public ReactiveCommand<Unit, Unit> DownloadProfileCommand { get; }
    public ReactiveCommand<Unit, Unit> ResetPacketLossCommand { get; }

    public MainViewModel(string peerId,
        string name,
        INetwork net,
        SimClient sim,
        MasterSwitch masterSwitch,
        Coordinator coordinator,
        Updater updater,
        GitHubProfiles github,
        PanelServer panels,
        ShareViewModel share,
        EnvironmentSync environmentSync,
        WeatherSync weatherSync,
        AircraftStateSync aircraftStateSync,
        WeightSync weightSync,   // only has to be made
        FenixViewModel fenix,
        Crew roles)
    {
        _roles = roles;
        Fenix = fenix;
        fenix.Sync.Settled += coordinator.SetSimbrief;
        coordinator.SetSimbrief(fenix.Sync.SettledId, fenix.Sync.Role);
        ClientName = name;
        var crew = net as CrewNetwork;
        _crew = crew;
        crew?.Rule.ObserveOn(RxApp.MainThreadScheduler).Subscribe(rule =>
        {
            _rule = rule;
            this.RaisePropertyChanged(nameof(PicksWhoJoins));
            this.RaisePropertyChanged(nameof(WhoJoinsNote));
        }).DisposeWith(_d);
        _control = masterSwitch;
        var transport = crew?.Inner ?? net;
        IsDirectMode = transport is DirectNetwork;
        if (transport is DirectNetwork directNet)
        {
            ListenInfo = $"Listening on UDP port {directNet.Port}, your IP: {NetworkConfig.LocalAddresses()}";
            _ = CheckFirewallAsync(directNet.Port, announce: false);
        }
        FixFirewallCommand = ReactiveCommand.CreateFromTask(async () =>
        {
            if (transport is DirectNetwork d) await CheckFirewallAsync(d.Port, announce: true);
        });
        PeerId = peerId;
        Share = share;

        sim.Aircraft
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(aircraft => Aircraft = aircraft)
            .DisposeWith(_d);

        var definitions = new BehaviorSubject<Definitions?>(null);
       sim.Aircraft
            .Select(FenixAirbusSupport.LoadProfile)
            .Subscribe(defs => definitions.OnNext(defs))
            .DisposeWith(_d);

        // Profiles load on the simulator's thread; what the window shows changes on the UI thread.
        definitions
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(defs => Errors = defs is { Count: 0 }
                ? _errors | ViewErrors.NotSupported
                : _errors & ~ViewErrors.NotSupported).DisposeWith(_d);

        definitions
            .Where(defs => defs != null)
            .Subscribe(defs => coordinator.Load(defs!))
            .DisposeWith(_d);

        definitions
            .Select(defs => defs == null ? string.Empty : string.Join("\n\n", defs.Notes))
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(notes => Notes = notes)
            .DisposeWith(_d);

        definitions
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(defs => HasEngineer = defs is null ? null : HasFlightEngineer(defs.Name))
            .DisposeWith(_d);

        definitions
            .Where(defs => defs != null)
            .Select(defs => Observable.FromAsync(async ct =>
            {
                if (await github.Check(defs!.Name, ExtrasFile(defs.Name), ct) is { } files) return files.Count > 0;
                // not on our page: the public server may have it
                if (!Updater.CanUpdateProfile(ExtraAircraft.All, defs.Name)) return false;
                var updatedAt = await updater.Check(defs.Name, ct);
                return updatedAt != null && updatedAt > defs.UpdatedAt;
            }))
            .Switch()
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(updateAvailable => NewProfileAvailable = updateAvailable).DisposeWith(_d);

        sim.Connected
            .Sample(TimeSpan.FromMilliseconds(250))
            .Select(connected => !connected)
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(notRunning => Errors = notRunning
                ? _errors | ViewErrors.NotRunning
                : _errors & ~ViewErrors.NotRunning)
            .DisposeWith(_d);

        sim.WasmReady
            .Sample(TimeSpan.FromMilliseconds(250))
            .Select(connected => !connected)
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(notLoaded => Errors = notLoaded
                ? _errors | ViewErrors.NotLoadedBridge
                : _errors & ~ViewErrors.NotLoadedBridge)
            .DisposeWith(_d);

        sim.WasmVersionReported
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(v =>
            {
                _bridgeVersion = v;
                this.RaisePropertyChanged(nameof(ErrorMessage));
            })
            .DisposeWith(_d);

        sim.WasmVersionMismatch
            .Sample(TimeSpan.FromMilliseconds(250))
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(notLoaded => Errors = notLoaded
                ? _errors | ViewErrors.BridgeMismatch
                : _errors & ~ViewErrors.BridgeMismatch)
            .DisposeWith(_d);

        sim.Conflict
            .Sample(TimeSpan.FromMilliseconds(250))
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(conflict => Errors = conflict
                ? _errors | ViewErrors.Conflict
                : _errors & ~ViewErrors.Conflict)
            .DisposeWith(_d);

        panels.BindFailed
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(failed => Errors = failed
                ? _errors | ViewErrors.PanelChannel
                : _errors & ~ViewErrors.PanelChannel)
            .DisposeWith(_d);

        net.IdTaken
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(taken => Errors = taken
                ? _errors | ViewErrors.IdTaken
                : _errors & ~ViewErrors.IdTaken)
            .DisposeWith(_d);

        // A handshake may still fail, so it is not shown, counted or announced.
        var connectedPeers = net.Peers
            .Select(peers => (ICollection<Peer>)peers.Where(p => p.Connected).ToArray());

        connectedPeers
            .Sample(TimeSpan.FromMilliseconds(250))
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(peers =>
            {
                UpdateConnections(peers);
                Fenix.Sync.Role = !Connected ? "none" : _joined ? "guest" : "creator";
            })
            .DisposeWith(_d);
        net.PeerLeft
            .Delay(TimeSpan.FromMilliseconds(500))
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(_ =>
            {
                if (Connected || IsBusy) return;
                _joined = false;
                if (environmentSync.IsHost) SyncRole = "Host";
            })
            .DisposeWith(_d);

        connectedPeers
            .Select(p => p.Count)
            .DistinctUntilChanged()
            .Scan(
                seed: (Prev: 0, Curr: 0),
                accumulator: (state, curr) => (Prev: state.Curr, Curr: curr))
            .Subscribe(x =>
            {
                if (x.Curr > x.Prev) UiSounds.Play("connect");
                else if (x.Curr < x.Prev) UiSounds.Play("disconnect");
            })
            .DisposeWith(_d);

        masterSwitch.Master
            .Sample(TimeSpan.FromMilliseconds(250))
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(isMaster =>
            {
                ShowTakeControl = !isMaster;
                OverlayChanged();
                if (isMaster && crew?.Riding == true) Ride(false);   // handed to us: somebody has to fly
            })
            .DisposeWith(_d);

        _selfId = masterSwitch.SelfId;
        masterSwitch.Holder
            .DistinctUntilChanged()
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(holder =>
            {
                _holder = holder;
                _holderSince = DateTime.UtcNow;
                _holderToAnnounce = holder;
                this.RaisePropertyChanged(nameof(ControlStatus));
                OverlayChanged();
                AnnounceHolder();
            })
            .DisposeWith(_d);

        environmentSync.Log
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(entry =>
            {
                SyncLog.Insert(0, new(entry.Time, entry.Message, entry.Level switch
                {
                    EnvironmentSync.SyncLevel.Error => ErrorBrush,
                    EnvironmentSync.SyncLevel.Warning => WarningBrush,
                    _ => InfoBrush
                }, entry.Level));
                while (SyncLog.Count > 50) SyncLog.RemoveAt(SyncLog.Count - 1);
                if (entry.Announce) Announcer.Say(entry.Message);
            })
            .DisposeWith(_d);

        // Nothing of the session came through yet: following starts here, not while still waiting at the door.
        void Follow()
        {
            _joined = true;
            roles.Join();
            masterSwitch.Join();
            environmentSync.Join();
            weatherSync.Reset();
        }
        if (crew is not null) crew.Entering += Follow;
        CancellationTokenSource? joining = null;
        var cancelled = false;
        crew?.Waiting
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(_ =>
            {
                if (joining is null || WaitingToJoin) return;
                joining.CancelAfter(TimeSpan.FromSeconds(75));   // the other PC gives up after 60
                WaitingToJoin = true;
                Announcer.Say("Waiting for the other pilot to accept you.");
            })
            .DisposeWith(_d);
        crew?.Requests
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(r => Ask(r.Count > 0 ? r[0] : null))
            .DisposeWith(_d);
        void Answer(bool yes)
        {
            if (_asking is not { } request) return;
            Announcer.Say($"{(request.Name.Length > 0 ? request.Name : "The pilot")} {(yes ? "accepted" : "refused")}.");
            crew?.Answer(request.Peer, yes);
        }
        AcceptJoinCommand = ReactiveCommand.Create(() => Answer(true));
        RefuseJoinCommand = ReactiveCommand.Create(() => Answer(false));
        CancelJoinCommand = ReactiveCommand.Create(() => { cancelled = true; joining?.Cancel(); });

        JoinCommand = ReactiveCommand.CreateFromTask(async () =>
        {
            if (IsBusy) return;
            var code = (ConnectionCode ?? string.Empty).Trim();
            if (IsDirectMode ? code.Length < 3 : code.Length != 8 && code.Length != PassengerCode.Length)
            {
                Announcer.Say(IsDirectMode ? "Enter the partner's IP address." : "Enter a code: 8 characters for a pilot, 10 for a passenger.");
                return;
            }
            // A code is upper case; an address or host name is left as typed.
            if (!IsDirectMode) code = code.ToUpperInvariant();
            ConnectionCode = code;
            var pilot = IsDirectMode ? null : PassengerCode.Target(code);
            if (!IsDirectMode && (pilot ?? code).Equals(PeerId, StringComparison.OrdinalIgnoreCase))
            {
                Errors |= ViewErrors.OwnCode;
                Avalonia.Threading.DispatcherTimer.RunOnce(() => Errors &= ~ViewErrors.OwnCode, TimeSpan.FromSeconds(10));
                return;
            }
            Announcer.Say($"Joining {SayTarget(code)}.");

            Errors &= ~(ViewErrors.Failed | ViewErrors.NotLetIn | ViewErrors.NoAnswer | ViewErrors.NotHost | ViewErrors.OldCode | ViewErrors.PassengerRefused);
            IsBusy = true;
            ConnectionResult result;
            cancelled = false;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            try
            {
                joining = cts;
                if (crew is null) Follow();
                result = await net.Connect(code, cts.Token);
                if (result == ConnectionResult.Failed && WaitingToJoin && !cancelled) result = ConnectionResult.NoAnswer;
                if (result == ConnectionResult.Success) SyncRole = "Following host";
            }
            finally
            {
                joining = null;
                WaitingToJoin = false;
                IsPassenger = net.IsPassenger;
                IsBusy = false;
            }

            // In a session already: a join that failed changes nothing there.
            if (result != ConnectionResult.Success && !Connected)
            {
                _joined = false;
                roles.Leave();
                masterSwitch.TakeControl();
                environmentSync.Leave();
                weatherSync.Reset();
                SyncRole = "Host";
            }

            if (IsPassenger) SyncRole = "Passenger";
            if (result == ConnectionResult.Success)
                Announcer.Say($"Joined {SayTarget(code)}{(IsPassenger ? " as a passenger" : "")}.");
            var error = result switch
            {
                ConnectionResult.Failed when !cancelled => ViewErrors.Failed,
                ConnectionResult.Rejected => ViewErrors.Rejected,
                ConnectionResult.Refused => pilot is null ? ViewErrors.NotLetIn : ViewErrors.OldCode,
                ConnectionResult.NoAnswer => ViewErrors.NoAnswer,
                ConnectionResult.NotHost => ViewErrors.NotHost,
                _ => ViewErrors.None
            };
            if (cancelled) Announcer.Say("Stopped waiting.");
            if (error == ViewErrors.None) return;
            Errors |= error;
            // Cleared on the UI thread: a thread-pool continuation would change bound state off it.
            Avalonia.Threading.DispatcherTimer.RunOnce(() => Errors &= ~error, TimeSpan.FromSeconds(10));
        });

        LeaveCommand = ReactiveCommand.Create(() =>
        {
            _leftAt = DateTime.UtcNow;
            _joined = false;
            Announcer.Say("Left the session.");
            environmentSync.Leave();
            weatherSync.Reset();
            SyncRole = "Host";
            net.Disconnect();
            roles.Leave();
            IsPassenger = false;
            masterSwitch.TakeControl();
            // Leaving is not an outage: unlock panels instead of holding for a return.
            coordinator.EndSync();
        });

        TakeControlCommand = ReactiveCommand.Create(roles.TakeAll);

        // Who is what and who has what: on the rows of the Onboard list.
        Observable.FromEvent(h => roles.Changed += h, h => roles.Changed -= h)
            .Sample(TimeSpan.FromMilliseconds(100))
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(_ => { foreach (var item in Connections) item.Crew(roles); })
            .DisposeWith(_d);
        Observable.FromEvent<string>(h => roles.Said += h, h => roles.Said -= h)
            .Subscribe(text => environmentSync.Write(EnvironmentSync.SyncLevel.Info, text, announce: true))
            .DisposeWith(_d);

        crew?.Refused
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(_ =>
            {
                if (!IsPassenger) return;
                LeaveCommand.Execute().Subscribe();
                Errors |= ViewErrors.PassengerRefused;
                Avalonia.Threading.DispatcherTimer.RunOnce(() => Errors &= ~ViewErrors.PassengerRefused, TimeSpan.FromSeconds(15));
            })
            .DisposeWith(_d);

        this.WhenAnyValue(x => x.PassengersAllowed)
            .Subscribe(on => PassengerJoinCode = on ? PassengerCode.Make(PeerId) : string.Empty)
            .DisposeWith(_d);
        this.WhenAnyValue(x => x.PassengerJoinCode)
            .Subscribe(c => { if (crew is not null) crew.OpenCode = c.Length > 0 ? c : null; })
            .DisposeWith(_d);
        NewPassengerCodeCommand = ReactiveCommand.Create(() =>
        {
            PassengerJoinCode = PassengerCode.Make(PeerId);
            Announcer.Say($"New passenger code: {Spell(PassengerJoinCode)}.");
        });
        CopyPassengerCodeCommand = ReactiveCommand.CreateFromTask(async () =>
        {
            if (CopyRequested is { } copy) await copy(PassengerJoinCode);
            Announcer.Say("Passenger code copied.");
        });

        ResetPacketLossCommand = ReactiveCommand.Create(() =>
        {
            net.ResetPacketLoss();
            Announcer.Say("Stats reset.");
        });

        CopyCodeCommand = ReactiveCommand.CreateFromTask(async () =>
        {
            try { if (CopyRequested is { } copy) await copy(PeerId); }
            catch (Exception e)
            {
                // another program holds the clipboard
                Log.Warning("[Application] Code not copied. {Error}", e.Message);
                Announcer.Say("Could not copy the code. Try again.");
                return;
            }
            Announcer.Say("Code copied.");
        });

        DownloadProfileCommand = ReactiveCommand.CreateFromTask(async ct =>
        {
            if (definitions.Value == null) return;
            var name = definitions.Value.Name;
            var files = await github.Check(name, ExtrasFile(name), ct);
            if (files is not null || !Updater.CanUpdateProfile(ExtraAircraft.All, name))
            {
                if (files is not { Count: > 0 } || !github.Save(files))
                {
                    Announcer.Say("Profile download failed.");
                    return;
                }
                definitions.OnNext(FenixAirbusSupport.LoadProfile(name));
                Announcer.Say("Profile updated.");
                return;
            }
            var cfg = await updater.Download(name, ct);
            if (cfg == null)
            {
                Announcer.Say("Profile download failed.");
                return;
            }
            if (Definitions.Save(name, cfg) is not { } defs)
            {
                Announcer.Say("Profile download failed.");
                return;
            }
            definitions.OnNext(defs);
            Announcer.Say("Profile updated.");
        });
    }

    // The Extras file that goes with a profile. The Fenix one isn't found by aircraft name.
    private static string? ExtrasFile(string profile) =>
        (FenixAirbusSupport.IsSupportedAircraft(profile) || profile == FenixAirbusSupport.SharedDefinitionName
            ? ExtraAircraft.WithProgram("fenix") : ExtraAircraft.For(profile))?.Source;

    public void Dispose() => _d.Dispose();

    [Flags]
    private enum ViewErrors : ushort
    {
        None            = 0b_0000_0000,
        Failed          = 0b_0000_0001,
        NotRunning      = 0b_0000_0010,
        NotSupported    = 0b_0000_0100,
        Rejected        = 0b_0000_1000,
        Conflict        = 0b_0001_0000,
        NotLoadedBridge = 0b_0010_0000,
        BridgeMismatch  = 0b_0100_0000,
        PanelChannel    = 0b_1000_0000,
        IdTaken         = 0b_0001_0000_0000,
        OwnCode         = 0b_0010_0000_0000,
        PassengerRefused = 0b_0100_0000_0000,
        NotLetIn        = 0b_1000_0000_0000,
        NoAnswer        = 0b_0001_0000_0000_0000,
        OldCode         = 0b_0010_0000_0000_0000,
        NotHost         = 0b_0100_0000_0000_0000
    }

    private static readonly IBrush InfoBrush = new SolidColorBrush(Color.Parse("#cbd5e1"));
    private static readonly IBrush GoodBrush = new SolidColorBrush(Color.Parse("#4CAF50"));
    private static readonly IBrush WarningBrush = new SolidColorBrush(Color.Parse("#FFC107"));
    private static readonly IBrush ErrorBrush = new SolidColorBrush(Color.Parse("#F44336"));

    public record SyncLogItem(DateTime Time, string Message, IBrush Brush, EnvironmentSync.SyncLevel Level)
    {
        /// <summary>The entry for a screen reader: severity in words, since colour alone says nothing.</summary>
        public string Spoken => Level switch
        {
            EnvironmentSync.SyncLevel.Error => $"Error: {Message}, {Time:HH:mm}",
            EnvironmentSync.SyncLevel.Warning => $"Warning: {Message}, {Time:HH:mm}",
            _ => $"{Message}, {Time:HH:mm}"
        };
    }

    /// <summary>
    /// Rows are updated in place rather than rebuilt every quarter second, so a screen reader
    /// reading the list does not lose its place while ping and loss change.
    /// </summary>
    private void UpdateConnections(ICollection<Peer> peers)
    {
        var current = peers.Select(p => p.PeerId).ToHashSet();

        foreach (var gone in Connections.Where(c => !current.Contains(c.PeerId)).ToArray())
        {
            Connections.Remove(gone);
            // After our own Leave, "you left" has been said; every peer going is no news.
            if (gone.Announced && DateTime.UtcNow - _leftAt > TimeSpan.FromSeconds(3))
                Announcer.Say($"{gone.Name} left.");
        }

        foreach (var peer in peers)
        {
            var name = string.IsNullOrWhiteSpace(peer.Name) ? "Unknown" : peer.Name;
            var isDirect = peer.Transport == Peer.TransportKind.Direct;
            var item = Connections.FirstOrDefault(c => c.PeerId == peer.PeerId);
            if (item is null)
            {
                item = new ConnectionItem(peer.PeerId);
                Connections.Add(item);
            }
            item.Update(name, peer.Ping, peer.PacketLoss, isDirect, peer.Passenger, showCode: !IsGuest);
            item.Crew(_roles);

            // A peer's name arrives a moment after its link; announce once it is known, or
            // after a few seconds by code, rather than "Unknown joined".
            if (!item.Announced && (name != "Unknown" || DateTime.UtcNow - item.FirstSeen > TimeSpan.FromSeconds(4)))
            {
                item.Announced = true;
                var who = name != "Unknown" ? name : IsPassenger ? Somebody : $"Pilot {Spell(peer.PeerId)}";
                Announcer.Say($"{who} joined{(peer.Passenger ? " as a passenger" : "")}, {(isDirect ? "direct" : "relay")}.");
            }
        }

        // Pilots on top. Moved, not rebuilt, for the same reason as above.
        var pilots = 0;
        for (var i = 0; i < Connections.Count; i++)
            if (!Connections[i].IsPassenger)
            {
                if (i != pilots) Connections.Move(i, pilots);
                pilots++;
            }

        for (var i = 0; i < Connections.Count; i++) Connections[i].HasSeparatorAfter = i < Connections.Count - 1;
        Connected = Connections.Any();
        if (pilots == 0 && _crew?.Riding == true) Ride(false);   // nobody left to fly
        this.RaisePropertyChanged(nameof(CanRide));

        // Names arrive after links: the status line and a pending "has control" catch up here.
        this.RaisePropertyChanged(nameof(ControlStatus));
        OverlayChanged();
        AnnounceHolder();
    }

    /// <summary>A code spelled out, so a screen reader reads "Q F Q Y" rather than a word.</summary>
    internal static string Spell(string code) => string.Join(' ', code.ToCharArray());
}

namespace FsCopilot.ViewModels;

using System.Collections.ObjectModel;
using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Disposables.Fluent;
using System.Reactive.Linq;
using Avalonia;
using Connection;
using Network;
using ReactiveUI;
using Simulation;

// The Fenix A319/A320/A321 card: MCDU and EFB sync, and Hurfi's shared sidestick. Shown with a Fenix loaded.
public sealed class FenixViewModel : ReactiveObject, IDisposable
{
    private readonly CompositeDisposable _d = new();
    private readonly CrewSideState _crewSideState;
    private readonly LocalJoystickService _localJoystickService;
    private readonly FenixSidestickProfileState _fenixSidestickProfileState;
    private readonly FenixSidestickCoordinator _fenixSidestickCoordinator;
    private string _aircraft = string.Empty;
    private string _fenixJoystickStatus = "No joystick selected.";
    private string _fenixJoystickPreview = "Live input preview unavailable.";
    private string _fenixTakeoverButtonStatus = "Takeover button preview unavailable.";
    private string _fenixRuntimeStatus = "Sidestick runtime status unavailable.";
    private double _fenixRollMarkerLeft = 103;
    private double _fenixRollMarkerTop = 103;
    private double _fenixPitchMarkerLeft = 103;
    private double _fenixPitchMarkerTop = 103;

    private readonly Settings _settings;

    public FenixSyncHelper Sync { get; }

    // This pilot's audio panels are shared (needs the other pilot's switch too).
    public bool ShareAudioPanels
    {
        get => _settings.FenixAcpShare;
        set
        {
            if (_settings.FenixAcpShare == value) return;
            _settings.FenixAcpShare = value;
            _settings.Save();
            Log.Information("[Fenix] Audio panels shared: {On}", value);
            this.RaisePropertyChanged();
        }
    }

    private string Aircraft
    {
        set
        {
            _aircraft = value;
            this.RaisePropertyChanged(nameof(FenixAircraftLoaded));
            this.RaisePropertyChanged(nameof(FenixLoadedAircraftText));
            this.RaisePropertyChanged(nameof(FenixSidestickActivationText));
            this.RaisePropertyChanged(nameof(FenixOperationalStatusText));
            this.RaisePropertyChanged(nameof(FenixOperationalArmed));
            this.RaisePropertyChanged(nameof(FenixOperationalStandby));
            this.RaisePropertyChanged(nameof(FenixOperationalDisabled));
        }
    }

    public bool FenixAircraftLoaded => FenixAirbusSupport.IsSupportedAircraft(_aircraft);
    public string FenixSidestickSummary => FenixSidestickProfileEnabled ? "Shared sidestick: on" : "Shared sidestick: off";
    public string FenixLoadedAircraftText =>
        string.IsNullOrWhiteSpace(_aircraft)
            ? "Current aircraft: waiting for Microsoft Flight Simulator."
            : $"Current aircraft: {_aircraft}";
    public string FenixSidestickActivationText =>
        !FenixSidestickProfileEnabled
            ? $"A320 sidestick mode is disabled. It only arms when {FenixAirbusSupport.DisplayName} is loaded and both connected clients enable the module."
            : FenixAircraftLoaded
                ? $"A320 sidestick capture is ready locally for {FenixAirbusSupport.DisplayName}. It engages when both connected clients have the module enabled and the bridge ready."
                : $"A320 sidestick mode is enabled, but it stays idle until {FenixAirbusSupport.DisplayName} is loaded.";
    public string FenixOperationalStatusText =>
        !FenixSidestickProfileEnabled
            ? "Feature disabled. FS Copilot will not capture sidestick input."
            : FenixAircraftLoaded
                ? "Feature ready. FS Copilot takes over Airbus sidestick merge logic only after both connected clients are ready."
                : $"Feature standing by. FS Copilot leaves your normal controls alone until {FenixAirbusSupport.DisplayName} is loaded.";
    public bool FenixOperationalArmed => FenixSidestickProfileEnabled && FenixAircraftLoaded;
    public bool FenixOperationalStandby => FenixSidestickProfileEnabled && !FenixAircraftLoaded;
    public bool FenixOperationalDisabled => !FenixSidestickProfileEnabled;
    public bool FenixConsentOverlayVisible => !FenixSidestickProfileEnabled;
    public double FenixSettingsOpacity => FenixConsentOverlayVisible ? 0.32 : 1.0;
    public bool FenixConsentAccepted => _fenixSidestickProfileState.ConsentAccepted;
    public bool FenixSetupChecklistVisible =>
        FenixSidestickProfileEnabled && !_fenixSidestickProfileState.SetupChecklistDismissed;
    public string FenixConsentTitle => _fenixSidestickProfileState.ConsentAccepted
        ? "A320 sidestick mode is currently disabled"
        : "Fenix A320 sidestick mode";
    public string FenixConsentBody => _fenixSidestickProfileState.ConsentAccepted
        ? "Re-enable the Airbus sidestick layer whenever you are back in a Fenix cockpit. Outside the Fenix A319 / A320 / A321 family, FS Copilot leaves your normal controls alone."
        : "This feature is experimental. It replaces the normal single-stream Fenix sidestick path with FS Copilot takeover, merging and priority logic. You can disable it again at any time from this tab.";
    public string FenixConsentButtonText => _fenixSidestickProfileState.ConsentAccepted
        ? "Enable A320 mode again"
        : "I agree, enable A320 mode";
    public string FenixExpectedEfbControlSide =>
        _crewSideState.SelectedSide == CrewSide.Captain ? "Left" : "Right";
    public string FenixSetupSeatText =>
        $"In the Fenix EFB on this client, open Sim Settings > Controls and set the control position to {FenixExpectedEfbControlSide}.";
    public string FenixSetupJoystickText =>
        "On first setup, choose the local joystick below. You can change the device, curve and takeover source at any time later.";
    public string FenixDynamicAuthorityText =>
        FenixDynamicAuthorityEditable
            ? "Optional latency reduction. When a pilot presses the sidestick priority button, FS Copilot can hand control ownership to that side instead of waiting for a full relay loop. The other client will follow this setting automatically."
            : "Controlled by the current FS Copilot control owner. This client mirrors the remote dynamic-authority setting automatically.";
    public string FenixSetupDismissText => "I checked the Fenix EFB side and my joystick selection.";
    public IReadOnlyList<Point> FenixRollCurvePoints => BuildCurvePolylinePoints(
        _fenixSidestickProfileState.RollDeadzone,
        _fenixSidestickProfileState.RollSensitivity,
        _fenixSidestickProfileState.RollExpo,
        _fenixSidestickProfileState.InvertRoll);
    public IReadOnlyList<Point> FenixPitchCurvePoints => BuildCurvePolylinePoints(
        _fenixSidestickProfileState.PitchDeadzone,
        _fenixSidestickProfileState.PitchSensitivity,
        _fenixSidestickProfileState.PitchExpo,
        _fenixSidestickProfileState.InvertPitch);

    public bool FenixSidestickProfileEnabled
    {
        get => _fenixSidestickProfileState.Enabled;
        set => _fenixSidestickProfileState.Enabled = value;
    }

    public double FenixPitchDeadzone
    {
        get => _fenixSidestickProfileState.PitchDeadzone;
        set => _fenixSidestickProfileState.PitchDeadzone = value;
    }

    public double FenixRollDeadzone
    {
        get => _fenixSidestickProfileState.RollDeadzone;
        set => _fenixSidestickProfileState.RollDeadzone = value;
    }

    public double FenixPitchSensitivity
    {
        get => _fenixSidestickProfileState.PitchSensitivity;
        set => _fenixSidestickProfileState.PitchSensitivity = value;
    }

    public double FenixRollSensitivity
    {
        get => _fenixSidestickProfileState.RollSensitivity;
        set => _fenixSidestickProfileState.RollSensitivity = value;
    }

    public double FenixPitchExpo
    {
        get => _fenixSidestickProfileState.PitchExpo;
        set => _fenixSidestickProfileState.PitchExpo = value;
    }

    public double FenixRollExpo
    {
        get => _fenixSidestickProfileState.RollExpo;
        set => _fenixSidestickProfileState.RollExpo = value;
    }

    public bool FenixInvertPitch
    {
        get => _fenixSidestickProfileState.InvertPitch;
        set => _fenixSidestickProfileState.InvertPitch = value;
    }

    public bool FenixInvertRoll
    {
        get => _fenixSidestickProfileState.InvertRoll;
        set => _fenixSidestickProfileState.InvertRoll = value;
    }

    public int FenixControllerIndex
    {
        get => _fenixSidestickProfileState.ControllerIndex;
        set
        {
            if (value < 0)
                return;

            // The model first: the number alone may mean another joystick next time.
            _fenixSidestickProfileState.ControllerModel =
                _localJoystickService.GetSnapshot().FirstOrDefault(d => d.Index == value).Model ?? string.Empty;
            _fenixSidestickProfileState.ControllerIndex = value;
            UpdateFenixJoystickStatus();
        }
    }

    public int FenixTakeoverButtonIndex
    {
        get => _fenixSidestickProfileState.TakeoverButtonIndex;
        set
        {
            _fenixSidestickProfileState.TakeoverButtonIndex = value;
            this.RaisePropertyChanged(nameof(FenixTakeoverButtonSelectionIndex));
            UpdateFenixJoystickStatus();
        }
    }

    public int FenixTakeoverButtonSelectionIndex
    {
        get => _fenixSidestickProfileState.TakeoverButtonIndex + 1;
        set
        {
            _fenixSidestickProfileState.TakeoverButtonIndex = Math.Clamp(value - 1, -1, 31);
            this.RaisePropertyChanged(nameof(FenixTakeoverButtonIndex));
            UpdateFenixJoystickStatus();
        }
    }

    public bool FenixDynamicAuthorityEnabled
    {
        get => _fenixSidestickCoordinator.GetEffectiveDynamicAuthorityEnabled();
        set
        {
            if (!FenixDynamicAuthorityEditable)
                return;

            _fenixSidestickProfileState.DynamicAuthorityEnabled = value;
        }
    }

    public bool FenixDynamicAuthorityEditable =>
        _fenixSidestickCoordinator.IsDynamicAuthorityEditable();

    public string FenixJoystickStatus
    {
        get => _fenixJoystickStatus;
        private set => this.RaiseAndSetIfChanged(ref _fenixJoystickStatus, value);
    }

    public string FenixJoystickPreview
    {
        get => _fenixJoystickPreview;
        private set => this.RaiseAndSetIfChanged(ref _fenixJoystickPreview, value);
    }

    public string FenixTakeoverButtonStatus
    {
        get => _fenixTakeoverButtonStatus;
        private set => this.RaiseAndSetIfChanged(ref _fenixTakeoverButtonStatus, value);
    }

    public string FenixRuntimeStatus
    {
        get => _fenixRuntimeStatus;
        private set => this.RaiseAndSetIfChanged(ref _fenixRuntimeStatus, value);
    }

    public double FenixRollMarkerLeft
    {
        get => _fenixRollMarkerLeft;
        private set => this.RaiseAndSetIfChanged(ref _fenixRollMarkerLeft, value);
    }

    public double FenixRollMarkerTop
    {
        get => _fenixRollMarkerTop;
        private set => this.RaiseAndSetIfChanged(ref _fenixRollMarkerTop, value);
    }

    public double FenixPitchMarkerLeft
    {
        get => _fenixPitchMarkerLeft;
        private set => this.RaiseAndSetIfChanged(ref _fenixPitchMarkerLeft, value);
    }

    public double FenixPitchMarkerTop
    {
        get => _fenixPitchMarkerTop;
        private set => this.RaiseAndSetIfChanged(ref _fenixPitchMarkerTop, value);
    }

    public ObservableCollection<JoystickDeviceOption> FenixJoystickDevices { get; } = [];
    public ObservableCollection<ButtonOption> FenixTakeoverButtons { get; } = [];

    public ReactiveCommand<Unit, Unit> EnableFenixSidestickProfileCommand { get; }
    public ReactiveCommand<Unit, Unit> DisableFenixSidestickProfileCommand { get; }
    public ReactiveCommand<Unit, Unit> DismissFenixSetupChecklistCommand { get; }
    public ReactiveCommand<string, Unit> ResetFenixAxisSettingCommand { get; }

    public FenixViewModel(SimClient sim, INetwork net, MasterSwitch masterSwitch, CrewSideState crewSideState,
        LocalJoystickService localJoystickService, FenixSidestickProfileState profileState,
        FenixSidestickCoordinator coordinator, FenixSidestickSessionState sessionState, FenixSyncHelper sync, Settings settings)
    {
        _settings = settings;
        Sync = sync;
        _crewSideState = crewSideState;
        _localJoystickService = localJoystickService;
        _fenixSidestickProfileState = profileState;
        _fenixSidestickCoordinator = coordinator;

        FenixTakeoverButtons.Add(new ButtonOption(-1, "Automatic from local Fenix red button"));
        for (var index = 0; index < 32; index++)
            FenixTakeoverButtons.Add(new ButtonOption(index, $"Button {index + 1}"));

        sim.Aircraft
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(aircraft => Aircraft = aircraft)
            .DisposeWith(_d);
        crewSideState.Changed
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(_ =>
            {
                this.RaisePropertyChanged(nameof(FenixExpectedEfbControlSide));
                this.RaisePropertyChanged(nameof(FenixSetupSeatText));
            })
            .DisposeWith(_d);
        profileState.Changed
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(_ => RaiseFenixSidestickProfileChanged())
            .DisposeWith(_d);
        // Who owns the dynamic authority setting follows the session and the control.
        sessionState.Changed.Select(_ => Unit.Default)
            .Merge(net.Peers.Select(_ => Unit.Default))
            .Merge(masterSwitch.Master.Select(_ => Unit.Default))
            .Sample(TimeSpan.FromMilliseconds(250))
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(_ => RaiseFenixDynamicAuthorityStateChanged())
            .DisposeWith(_d);
        localJoystickService.Devices
            .ObserveOn(RxApp.MainThreadScheduler)
            .Subscribe(UpdateFenixJoystickDevices)
            .DisposeWith(_d);
        Observable.Interval(TimeSpan.FromMilliseconds(150), RxApp.MainThreadScheduler)
            .Where(_ => FenixAircraftLoaded)
            .Subscribe(_ => UpdateFenixJoystickPreview())
            .DisposeWith(_d);

        EnableFenixSidestickProfileCommand = ReactiveCommand.Create(() =>
        {
            var firstConsent = !_fenixSidestickProfileState.ConsentAccepted;
            _fenixSidestickProfileState.ConsentAccepted = true;
            if (firstConsent)
                _fenixSidestickProfileState.SetupChecklistDismissed = false;
            _fenixSidestickProfileState.Enabled = true;
        });
        DisableFenixSidestickProfileCommand = ReactiveCommand.Create(() =>
        {
            _fenixSidestickProfileState.Enabled = false;
        });
        DismissFenixSetupChecklistCommand = ReactiveCommand.Create(() =>
        {
            _fenixSidestickProfileState.SetupChecklistDismissed = true;
        });
        ResetFenixAxisSettingCommand = ReactiveCommand.Create<string>(ResetFenixAxisSetting);
    }

    public void Dispose() => _d.Dispose();

    private void RaiseFenixSidestickProfileChanged()
    {
        this.RaisePropertyChanged(nameof(FenixSidestickProfileEnabled));
        this.RaisePropertyChanged(nameof(FenixSidestickSummary));
        this.RaisePropertyChanged(nameof(FenixConsentOverlayVisible));
        this.RaisePropertyChanged(nameof(FenixSettingsOpacity));
        this.RaisePropertyChanged(nameof(FenixConsentAccepted));
        this.RaisePropertyChanged(nameof(FenixSetupChecklistVisible));
        this.RaisePropertyChanged(nameof(FenixConsentTitle));
        this.RaisePropertyChanged(nameof(FenixConsentBody));
        this.RaisePropertyChanged(nameof(FenixConsentButtonText));
        this.RaisePropertyChanged(nameof(FenixSidestickActivationText));
        this.RaisePropertyChanged(nameof(FenixOperationalStatusText));
        this.RaisePropertyChanged(nameof(FenixOperationalArmed));
        this.RaisePropertyChanged(nameof(FenixOperationalStandby));
        this.RaisePropertyChanged(nameof(FenixOperationalDisabled));
        this.RaisePropertyChanged(nameof(FenixRollCurvePoints));
        this.RaisePropertyChanged(nameof(FenixPitchCurvePoints));
        this.RaisePropertyChanged(nameof(FenixPitchDeadzone));
        this.RaisePropertyChanged(nameof(FenixRollDeadzone));
        this.RaisePropertyChanged(nameof(FenixPitchSensitivity));
        this.RaisePropertyChanged(nameof(FenixRollSensitivity));
        this.RaisePropertyChanged(nameof(FenixPitchExpo));
        this.RaisePropertyChanged(nameof(FenixRollExpo));
        this.RaisePropertyChanged(nameof(FenixInvertPitch));
        this.RaisePropertyChanged(nameof(FenixInvertRoll));
        this.RaisePropertyChanged(nameof(FenixControllerIndex));
        this.RaisePropertyChanged(nameof(FenixTakeoverButtonIndex));
        this.RaisePropertyChanged(nameof(FenixTakeoverButtonSelectionIndex));
        this.RaisePropertyChanged(nameof(FenixDynamicAuthorityEnabled));
        this.RaisePropertyChanged(nameof(FenixDynamicAuthorityEditable));
        this.RaisePropertyChanged(nameof(FenixDynamicAuthorityText));
        UpdateFenixJoystickStatus();
        UpdateFenixJoystickPreview();
    }

    private void RaiseFenixDynamicAuthorityStateChanged()
    {
        this.RaisePropertyChanged(nameof(FenixDynamicAuthorityEnabled));
        this.RaisePropertyChanged(nameof(FenixDynamicAuthorityEditable));
        this.RaisePropertyChanged(nameof(FenixDynamicAuthorityText));
    }

    private void UpdateFenixJoystickDevices(IReadOnlyList<LocalJoystickService.JoystickDeviceInfo> devices)
    {
        var byIndex = devices.ToDictionary(device => device.Index, device => device.Name);

        for (var index = 0; index < LocalJoystickService.MaxSupportedJoysticks; index++)
        {
            var displayName = byIndex.TryGetValue(index, out var name)
                ? name
                : $"Joystick {index}: not detected";
            var option = new JoystickDeviceOption(index, displayName);

            if (index >= FenixJoystickDevices.Count)
            {
                FenixJoystickDevices.Add(option);
            }
            else if (FenixJoystickDevices[index] != option)
            {
                FenixJoystickDevices[index] = option;
            }
        }

        while (FenixJoystickDevices.Count > LocalJoystickService.MaxSupportedJoysticks)
            FenixJoystickDevices.RemoveAt(FenixJoystickDevices.Count - 1);

        UpdateFenixJoystickStatus();
    }

    private void UpdateFenixJoystickStatus()
    {
        var selected = FenixJoystickDevices.FirstOrDefault(device => device.Index == _fenixSidestickProfileState.ControllerIndex);
        FenixJoystickStatus = selected == null
            ? $"Selected joystick {FenixControllerIndex}."
            : $"Selected device: {selected.DisplayName}";
        FenixTakeoverButtonStatus = _fenixSidestickProfileState.TakeoverButtonIndex < 0
            ? "Takeover source: automatic from the local Fenix red button. FS Copilot reads the real hardware press, suppresses the continued native Fenix action, and keeps takeover logic local to this client."
            : $"Takeover source: local Button {_fenixSidestickProfileState.TakeoverButtonIndex + 1}.";
    }

    private void UpdateFenixJoystickPreview()
    {
        if (_localJoystickService.TryReadSample(_fenixSidestickProfileState.ControllerIndex, _fenixSidestickProfileState.ControllerModel, out var sample))
        {
            var pressedButtons = DescribePressedButtons(sample.Buttons);
            var takeoverPressed = IsConfiguredButtonPressed(sample.Buttons, _fenixSidestickProfileState.TakeoverButtonIndex);
            UpdateCurveMarkers(sample);
            FenixJoystickPreview =
                $"Live input preview: pitch {-sample.YAxis:0.00}, roll {sample.XAxis:0.00}, buttons {pressedButtons}.";
            FenixTakeoverButtonStatus = _fenixSidestickProfileState.TakeoverButtonIndex < 0
                ? "Takeover source: automatic from the local Fenix red button. FS Copilot reads the real hardware press, suppresses the continued native Fenix action, and keeps takeover logic local to this client."
                : $"Takeover source local Button {_fenixSidestickProfileState.TakeoverButtonIndex + 1}: {(takeoverPressed ? "pressed" : "released")}.";
        }
        else
        {
            ResetCurveMarkers();
            FenixJoystickPreview = $"No live input detected for joystick {_fenixSidestickProfileState.ControllerIndex}.";
            FenixTakeoverButtonStatus = _fenixSidestickProfileState.TakeoverButtonIndex < 0
                ? "Takeover source: automatic from the local Fenix red button. FS Copilot reads the real hardware press, suppresses the continued native Fenix action, and keeps takeover logic local to this client."
                : $"Takeover source local Button {_fenixSidestickProfileState.TakeoverButtonIndex + 1}: unavailable.";
        }

        var runtime = _fenixSidestickCoordinator.GetRuntimeSnapshot();
        FenixRuntimeStatus =
            $"Runtime: {(runtime.IsMaster ? "Master" : "Slave")}, seat {runtime.Seat}, session {(runtime.SessionActive ? "armed" : "waiting")}, dynamic {(runtime.DynamicAuthorityActive ? "on" : "off")}, bridge {runtime.BridgeControlState}, priority {runtime.PriorityState}, dual {(runtime.DualInputActive ? "on" : "off")}, " +
            $"CAPT PB {(runtime.CaptTakeoverPressed ? "on" : "off")}, FO PB {(runtime.FoTakeoverPressed ? "on" : "off")}, merged pitch {runtime.MergedPitch:0.00}, roll {runtime.MergedRoll:0.00}, " +
            $"lights Cg:{runtime.CaptGreen} Fg:{runtime.FoGreen} Ca:{runtime.CaptRedArrow} Fa:{runtime.FoRedArrow}.";
    }

    private static string DescribePressedButtons(int buttons)
    {
        if (buttons == 0)
            return "none";

        var pressed = new List<string>();
        for (var index = 0; index < 32; index++)
        {
            if (IsConfiguredButtonPressed(buttons, index))
                pressed.Add((index + 1).ToString());
        }

        return pressed.Count == 0 ? "none" : string.Join(", ", pressed);
    }

    private static bool IsConfiguredButtonPressed(int buttons, int buttonIndex) =>
        buttonIndex >= 0 && buttonIndex < 32 && (((uint)buttons >> buttonIndex) & 1u) != 0;

    private void UpdateCurveMarkers(LocalJoystickService.LocalJoystickSample sample)
    {
        UpdateCurveMarker(
            input: sample.XAxis,
            deadzone: _fenixSidestickProfileState.RollDeadzone,
            sensitivity: _fenixSidestickProfileState.RollSensitivity,
            expo: _fenixSidestickProfileState.RollExpo,
            invert: _fenixSidestickProfileState.InvertRoll,
            setLeft: value => FenixRollMarkerLeft = value,
            setTop: value => FenixRollMarkerTop = value);

        UpdateCurveMarker(
            input: -sample.YAxis,
            deadzone: _fenixSidestickProfileState.PitchDeadzone,
            sensitivity: _fenixSidestickProfileState.PitchSensitivity,
            expo: _fenixSidestickProfileState.PitchExpo,
            invert: _fenixSidestickProfileState.InvertPitch,
            setLeft: value => FenixPitchMarkerLeft = value,
            setTop: value => FenixPitchMarkerTop = value);
    }

    private void ResetCurveMarkers()
    {
        FenixRollMarkerLeft = 103;
        FenixRollMarkerTop = 103;
        FenixPitchMarkerLeft = 103;
        FenixPitchMarkerTop = 103;
    }

    private static void UpdateCurveMarker(
        double input,
        double deadzone,
        double sensitivity,
        double expo,
        bool invert,
        Action<double> setLeft,
        Action<double> setTop)
    {
        const double canvasSize = 220.0;
        const double markerSize = 14.0;

        var shapedOutput = ShapeCurveValue(input, deadzone, sensitivity, expo, invert);
        var x = ((Math.Clamp(input, -1.0, 1.0) + 1.0) * 0.5) * canvasSize;
        var y = canvasSize - (((shapedOutput + 1.0) * 0.5) * canvasSize);

        setLeft(Math.Clamp(x - (markerSize / 2.0), 0.0, canvasSize - markerSize));
        setTop(Math.Clamp(y - (markerSize / 2.0), 0.0, canvasSize - markerSize));
    }

    private static IReadOnlyList<Point> BuildCurvePolylinePoints(double deadzone, double sensitivity, double expo, bool invert)
    {
        const int samples = 41;
        const double canvasSize = 220.0;
        var points = new List<Point>(samples);

        for (var sampleIndex = 0; sampleIndex < samples; sampleIndex++)
        {
            var input = -1.0 + (sampleIndex / (double)(samples - 1)) * 2.0;
            var output = ShapeCurveValue(input, deadzone, sensitivity, expo, invert);
            var x = ((input + 1.0) * 0.5) * canvasSize;
            var y = canvasSize - (((output + 1.0) * 0.5) * canvasSize);
            points.Add(new Point(x, y));
        }

        return points;
    }

    private void ResetFenixAxisSetting(string? setting)
    {
        switch (setting)
        {
            case "roll-sensitivity":
                FenixRollSensitivity = FenixSidestickProfileState.DefaultSensitivity;
                break;
            case "roll-curve":
                FenixRollExpo = FenixSidestickProfileState.DefaultExpo;
                break;
            case "roll-deadzone":
                FenixRollDeadzone = FenixSidestickProfileState.DefaultDeadzone;
                break;
            case "pitch-sensitivity":
                FenixPitchSensitivity = FenixSidestickProfileState.DefaultSensitivity;
                break;
            case "pitch-curve":
                FenixPitchExpo = FenixSidestickProfileState.DefaultExpo;
                break;
            case "pitch-deadzone":
                FenixPitchDeadzone = FenixSidestickProfileState.DefaultDeadzone;
                break;
        }
    }

    private static double ShapeCurveValue(double input, double deadzone, double sensitivity, double expo, bool invert)
    {
        var clampedInput = Math.Clamp(input, -1.0, 1.0);
        var magnitude = Math.Abs(clampedInput);
        var effectiveDeadzone = Math.Clamp(deadzone, 0.0, 0.95);
        if (magnitude <= effectiveDeadzone)
            return 0.0;

        var normalizedMagnitude = (magnitude - effectiveDeadzone) / Math.Max(1e-6, 1.0 - effectiveDeadzone);
        var curvedMagnitude = normalizedMagnitude * (1.0 - expo) + Math.Pow(normalizedMagnitude, 3.0) * expo;
        var shaped = Math.Sign(clampedInput) * Math.Clamp(curvedMagnitude * sensitivity, -1.0, 1.0);
        return invert ? -shaped : shaped;
    }

    public sealed record JoystickDeviceOption(int Index, string DisplayName)
    {
        public override string ToString() => DisplayName;
    }

    public sealed record ButtonOption(int Index, string DisplayName)
    {
        public override string ToString() => DisplayName;
    }
}

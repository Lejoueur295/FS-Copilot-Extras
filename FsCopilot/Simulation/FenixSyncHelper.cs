namespace FsCopilot.Simulation;

using ReactiveUI;

// Runs FenixSync, the "fenix" mode of FsCopilotExtras.exe next to the app: it keeps the MCDU, the EFB and the
// aircraft options of both Fenix A320s the same. The app tells it, through FenixSync.ini, who made the session and
// that pilot's SimBrief ID.
public sealed class FenixSyncHelper : ReactiveObject, IDisposable
{
    // The name its messages carry on the bridge.
    public const string Instrument = "FENIXSYNC";
    private const string SettingsFile = "fenix-sync.json";
    private static readonly string Exe = Path.Combine(AppContext.BaseDirectory, "FsCopilotExtras.exe");
    private static readonly string Ini = Path.Combine(AppContext.BaseDirectory, "FenixSync.ini");
    private readonly object _gate = new();
    private Process? _process;
    private bool _disposed;
    private Timer? _typing;
    private string _writtenId = "";
    private string _role = "none", _simbriefId, _status = "Starting...";

    public sealed record Saved(string SimbriefId);

    // The SimBrief ID, once its typing stopped, or the role changed. (The box is the same one for every aircraft.)
    public event Action<string, string>? Settled;
    public string SettledId { get { lock (_gate) return _writtenId; } }

    private readonly IDisposable _aircraft;
    private bool _wanted;

    // Runs from the first Fenix that is loaded until the app closes, never for another aircraft.
    public FenixSyncHelper(Connection.SimClient sim)
    {
        _simbriefId = LocalStateStorage.Load(SettingsFile, new Saved(""), FenixStorage.Default.Saved).SimbriefId ?? "";
        _writtenId = _simbriefId;
        WriteIni();
        _aircraft = sim.Aircraft.Subscribe(a =>
        {
            if (_wanted || !FenixAirbusSupport.IsSupportedAircraft(a)) return;
            _wanted = true;
            Start();
        });
    }

    public string Status { get => _status; private set => this.RaiseAndSetIfChanged(ref _status, value); }

    public string SimbriefId
    {
        get => _simbriefId;
        set
        {
            value = new string((value ?? "").Where(c => !char.IsControl(c) && c != '=').Take(64).ToArray()).Trim();
            if (value == _simbriefId) return;
            this.RaiseAndSetIfChanged(ref _simbriefId, value);
            // Wait until the typing stops, so that half an ID never reaches the EFBs.
            _typing?.Dispose();
            _typing = new Timer(_ => SaveId(), null, 1500, Timeout.Infinite);
        }
    }

    private void SaveId()
    {
        LocalStateStorage.Save(SettingsFile, new Saved(_simbriefId), FenixStorage.Default.Saved);
        lock (_gate) _writtenId = _simbriefId;
        WriteIni();
    }

    // "creator", "guest", or "none" outside a session.
    public string Role
    {
        get => _role;
        set { if (value == _role) return; this.RaiseAndSetIfChanged(ref _role, value); WriteIni(); Log.Information("[FenixSync] Session role: {Role}", value); }
    }

    private void WriteIni()
    {
        Settled?.Invoke(SettledId, _role);
        lock (_gate)
            try
            {
                // Written aside first, so that FenixSync never reads half a file.
                File.WriteAllText(Ini + ".new", $"# Written by FS Copilot.{Environment.NewLine}Role={_role}{Environment.NewLine}SimbriefId={_writtenId}{Environment.NewLine}");
                File.Move(Ini + ".new", Ini, true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Warning("[FenixSync] Settings not written: {Error}", e.Message); }
    }

    private void Start()
    {
        if (_disposed) return;
        if (!File.Exists(Exe)) { Status = "FsCopilotExtras.exe is missing: MCDU and EFB are not synced"; return; }
        if (ExtraAircraft.WithProgram("fenix") is null) { Status = @"Extras\fenix-a320.yaml is missing: MCDU and EFB are not synced"; return; }
        try
        {
            var p = new Process
            {
                StartInfo = new(Exe, $"fenix --parent {Environment.ProcessId}") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8, WorkingDirectory = AppContext.BaseDirectory },
                EnableRaisingEvents = true
            };
            p.OutputDataReceived += (_, e) => Line(e.Data);
            p.Exited += (_, _) =>
            {
                if (_disposed) return;
                Log.Warning("[FenixSync] Stopped, starting again in 5 seconds");
                Status = "Stopped, starting again...";
                Task.Delay(5000).ContinueWith(_ => Start());
            };
            p.Start(); p.BeginOutputReadLine(); _process = p;
        }
        catch (Exception e) { Status = "Could not start FenixSync"; Log.Error(e, "[FenixSync] Could not start"); }
    }

    private void Line(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        Log.Information("[FenixSync] {Line}", line);
        var text = line.Length > 9 && line[2] == ':' ? line[9..] : line;
        if (text.StartsWith("waiting for")) Status = "Waiting for the Fenix A320";
        else if (text.StartsWith("FenixSync started")) Status = "Waiting for the Fenix A320";
        else if (text.StartsWith("aircraft:")) Status = "Fenix found, waiting for the other pilot";
        else if (text.StartsWith("connected to")) Status = "In sync with the other pilot";
        else if (text.StartsWith("the other pilot is gone")) Status = "Fenix found, waiting for the other pilot";
        else if (text.StartsWith("Fenix does not answer")) Status = "The Fenix app does not answer yet";
        else if (text.StartsWith("Fenix answers again")) Status = "Fenix found";
        else if (text.Contains("already running")) Status = "Another FenixSync is running: close it";
    }

    public void Dispose()
    {
        _disposed = true;
        _aircraft.Dispose();
        _typing?.Dispose();
        SaveId();
        Role = "none";   // FenixSync sees the app close, puts the settings back and closes
        _process?.Dispose();
    }
}

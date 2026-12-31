namespace FsCopilot.ViewModels;

using ReactiveUI;

public sealed class UpdateAvailableViewModel : ReactiveObject
{
    private readonly CancellationTokenSource _cts = new();
    private readonly IDisposable _watch;
    private bool _busy;
    private bool _byHand;
    private string _buttonText = "";

    public string CurrentVersion { get; }
    public string LatestVersion { get; }

    public bool Busy
    {
        get => _busy;
        private set => this.RaiseAndSetIfChanged(ref _busy, value);
    }

    public string ButtonText
    {
        get => _buttonText;
        private set => this.RaiseAndSetIfChanged(ref _buttonText, value);
    }

    public ReactiveCommand<Unit, Unit> InstallCommand { get; }
    public ReactiveCommand<Unit, Unit> LaterCommand { get; }

    public event Action? CloseRequested;

    public UpdateAvailableViewModel(AppUpdate update, string currentVersion, AppRelease release)
    {
        CurrentVersion = currentVersion;
        LatestVersion = release.Version;
        _byHand = release.Zip is null || !update.CanInstall;
        // A new bridge needs the simulator closed, so nothing changes in the middle of a flight.
        ButtonText = Offer();
        // The window may stay open while the pilot starts the simulator.
        _watch = Observable.Interval(TimeSpan.FromSeconds(2), RxApp.MainThreadScheduler).Where(_ => !Busy).Subscribe(_ => ButtonText = Offer());

        InstallCommand = ReactiveCommand.CreateFromTask(async () =>
        {
            if (_byHand)
            {
                Process.Start(new ProcessStartInfo { FileName = release.Page, UseShellExecute = true });
                CloseRequested?.Invoke();
                return;
            }

            Busy = true;
            ButtonText = "Downloading";
            Accessibility.Announcer.Say("Downloading.");
            var progress = new Progress<int>(p => { if (Busy) ButtonText = $"Downloading {p}%"; });
            var ok = await update.Download(release, ((IProgress<int>)progress).Report, _cts.Token);
            Busy = false;
            if (ok)
            {
                var sim = AppUpdate.SimRunning;   // now, not when the window opened
                update.StartAgain = !sim;
                Accessibility.Announcer.Say(sim ? "Downloaded. It installs when you close FS Copilot." : "Installing. FS Copilot starts again.");
                CloseRequested?.Invoke();
            }
            else if (!_cts.IsCancellationRequested)
            {
                _byHand = true;
                ButtonText = "Open GitHub";
                Accessibility.Announcer.Say("The download didn't work. Open GitHub button.");
            }
        }, this.WhenAnyValue(x => x.Busy, busy => !busy));

        LaterCommand = ReactiveCommand.Create(() => CloseRequested?.Invoke());
    }

    private string Offer() => _byHand ? "Open GitHub" : AppUpdate.SimRunning ? "Install when I close FS Copilot" : "Install";

    public void Closed()
    {
        _watch.Dispose();
        _cts.Cancel();
    }
}

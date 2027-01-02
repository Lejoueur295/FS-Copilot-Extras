namespace FsCopilot;

using System.Globalization;
using System.Reflection;
using Audio;
using Connection;
using Microsoft.Extensions.DependencyInjection;
using Network;
using ReactiveUI.Avalonia;
using ReactiveUI.Avalonia.Splat;
using Serilog;
using Serilog.Events;
using Simulation;
using ViewModels;

sealed class Program
{
    // The relay and STUN host is the server saved in the login window (xray447), default
    // p2p.fscopilot.com, overridable with --server <host> or --relay <host>. This build speaks
    // xiprox's relay protocol v2 and falls back to v1 for a relay that only speaks that, as
    // p2p.fscopilot.com does (RelayNetwork). IP direct mode uses no server at all.

    [STAThread]
    public static void Main(string[] args)
    {
        // Elevated one-shot helpers for IP direct mode (GrainLin-0507): add or remove the
        // firewall rule and exit. Started by the app itself with Verb=runas; no UI, no log file.
        if (args.Any(a => string.Equals(a, "--install-firewall", StringComparison.OrdinalIgnoreCase)))
        {
            Environment.ExitCode = Firewall.Apply() ? 0 : 1;
            return;
        }
        if (args.Any(a => string.Equals(a, "--uninstall-firewall", StringComparison.OrdinalIgnoreCase)))
        {
            Environment.ExitCode = Firewall.Remove() ? 0 : 1;
            return;
        }

        // For whoever edits Definitions/gsx.yaml: --check-gsx <aircraft> writes what it says to gsx-check.txt.
        // Nothing is started.
        if (Option(args, "--check-gsx") is { } aircraft)
        {
            var file = GsxAircraft.Load(aircraft);
            System.IO.File.WriteAllLines(System.IO.Path.Combine(AppContext.BaseDirectory, "gsx-check.txt"),
            [
                $"Aircraft: {aircraft}",
                $"Decided by gsx.yaml: {(file.Decides.Count == 0 ? "nothing" : string.Join(", ", file.Decides))}",
                .. file.Set.Select(x => $"Written to GSX: {x.Target}.{x.Name} = {x.Value}"),
                "Options for this aircraft:",
                .. file.Over(new GsxOptions()).Lines()
            ]);
            return;
        }

        // --check writes check.txt: the simulators setup finds, and how every profile here loads. Nothing is started or changed.
        if (args.Any(a => string.Equals(a, "--check", StringComparison.OrdinalIgnoreCase)))
        {
            System.IO.File.WriteAllLines(System.IO.Path.Combine(AppContext.BaseDirectory, "check.txt"),
                [.. Installer.Report(), .. Definitions.Report()]);
            return;
        }

        if (HoppieRedirect.RunHelper(args)) return;   // elevated helper of HoppieSync
        if (AppUpdate.RunHelper(args)) return;        // the new version, putting itself in place

        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.InvariantCulture;

        var isDev = args.Any(a => string.Equals(a, "--dev", StringComparison.OrdinalIgnoreCase));
        var isDebug = args.Any(a => string.Equals(a, "--debug", StringComparison.OrdinalIgnoreCase));
        var version = Assembly.GetEntryAssembly()?
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion
            .Split('+')[0] ?? "unknown";

        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Debug()
            .WriteTo.Console()
            .WriteTo.File(
                // Next to the exe, wherever it was started from: testers sent a log without the flight in it.
                path: System.IO.Path.Combine(AppContext.BaseDirectory, "log"),
                rollingInterval: RollingInterval.Infinite,
                // At most about 90 MB in all: three files of 30 MB, the oldest deleted (log, log_001, ...).
                rollOnFileSizeLimit: true,
                shared: true,
                retainedFileCountLimit: 3,
                fileSizeLimitBytes: 30L * 1024 * 1024,
                outputTemplate: "[{Timestamp:HH:mm:ss.fff}] {Message:lj}{NewLine}{Exception}",
                restrictedToMinimumLevel: isDev || isDebug ? LogEventLevel.Verbose : LogEventLevel.Debug
            )
            .CreateLogger();

        // An error in a button's command would close the app, without putting the pilot's own options back.
        ReactiveUI.RxApp.DefaultExceptionHandler = System.Reactive.Observer.Create<Exception>(e => Log.Error(e, "[Application] A command failed"));

        try
        {
            Log.Information("[Application] Loaded {Version} version", version);
            BuildAvaloniaApp(args).StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "[Application] Something went wrong");
        }
        finally
        {
            Log.CloseAndFlush();
        }
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp() => BuildAvaloniaApp([]);

    /// <summary>The value after <paramref name="flag"/>, or null when it is absent or last.</summary>
    private static string? Option(string[] args, string flag)
    {
        var i = Array.FindIndex(args, a => string.Equals(a, flag, StringComparison.OrdinalIgnoreCase));
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    public static AppBuilder BuildAvaloniaApp(string[] args)
    {
        var isDev = args.Any(a => string.Equals(a, "--dev", StringComparison.OrdinalIgnoreCase));
        // var isExperimental = args.Any(a => string.Equals(a, "--experimental", StringComparison.OrdinalIgnoreCase));
        // Server, transport and identity overrides. --server <host> (Johnsmz13) and --relay <host>
        // (xiprox) both override the server saved in the login window (xray447). A bare --relay with
        // no host after it keeps Johnsmz13's meaning, relay links only; --p2p is direct links only.
        // --peer-id lets a harness name both instances of a one-machine test before they start.
        var relayIndex = Array.FindIndex(args, a => string.Equals(a, "--relay", StringComparison.OrdinalIgnoreCase));
        var relayHost = relayIndex >= 0 && relayIndex + 1 < args.Length && !args[relayIndex + 1].StartsWith("--")
            ? args[relayIndex + 1]
            : null;
        var relayNetwork = relayIndex >= 0 && relayHost is null;
        var p2pNetwork = args.Any(a => string.Equals(a, "--p2p", StringComparison.OrdinalIgnoreCase));
        var serverOverride = relayHost ?? Option(args, "--server");
        var peerIdOverride = Option(args, "--peer-id");
        // GrainLin-0507's switches: --direct for IP direct mode, --direct-port <port> for its port.
        var ipDirect = args.Any(a => string.Equals(a, "--direct", StringComparison.OrdinalIgnoreCase));
        var directPortOverride = int.TryParse(Option(args, "--direct-port"), out var dp) && dp is > 0 and <= 65535 ? dp : (int?)null;
        var trafficOptions = TrafficOptions.Parse(args);
        // xiprox's development switch: --no-direct forces every link through the relay.
        var direct = !args.Any(a => string.Equals(a, "--no-direct", StringComparison.OrdinalIgnoreCase));
        if (serverOverride is not null) Log.Warning("[Application] Server overridden: {Host}", serverOverride);

        return AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .UseReactiveUIWithMicrosoftDependencyResolver(
                services =>
                {
                    services.AddSingleton(Settings.Load());
                    // Read when traffic is first used, which is after Connection settings has saved.
                    services.AddSingleton(_ => ConnectionConfig.Load().ShareGroundVehicles && !trafficOptions.Ground
                        ? trafficOptions with { Ground = true }
                        : trafficOptions);
                    services.AddSingleton(new SimClient(!isDev ? "FS Copilot" : "FS Copilot DEV"));
                    var panelServer = new PanelServer();
                    services.AddSingleton(panelServer);
                    services.AddSingleton(new SimTraffic(!isDev ? "FS Copilot (Traffic)" : "FS Copilot DEV (Traffic)"));
                    services.AddSingleton<SetupViewModel>();
                    services.AddSingleton<LoginViewModel>();
                    services.AddSingleton(new Updater("http://p2p.fscopilot.com:2320"));
                    services.AddSingleton(new AppUpdate(new HttpClient { Timeout = TimeSpan.FromSeconds(30) }, AppContext.BaseDirectory, App.Version));
                    services.AddSingleton(new GitHubProfiles(new HttpClient { Timeout = TimeSpan.FromSeconds(15) }, AppContext.BaseDirectory, App.Version));

                    if (!isDev)
                    {
                        services.AddSingleton<INetwork>(sp =>
                        {
                            var cfg = ConnectionConfig.Load();
                            var host = serverOverride ?? cfg.ServerAddress;
                            var peerId = peerIdOverride ?? cfg.PeerId;
                            // A command-line switch wins for this run; otherwise Connection settings decides.
                            var mode = ipDirect ? ConnectionModes.IpDirect
                                : p2pNetwork ? ConnectionModes.Direct
                                : relayNetwork || !direct ? ConnectionModes.Relay
                                : ConnectionModes.Normalize(cfg.ConnectionMode);
                            Log.Information("[Application] Server {Host}, connection type {Mode}", host, mode);
                            var keys = new SessionKeys(peerId);
                            var settings = sp.GetRequiredService<Settings>();
                            return new CrewNetwork(mode switch
                            {
                                ConnectionModes.Direct => new P2PNetwork(host, peerId, cfg.Username, keys: keys),
                                ConnectionModes.IpDirect => new DirectNetwork(peerId, cfg.Username,
                                    directPortOverride ?? cfg.DirectPort, "0.0.0.0", keys),
                                ConnectionModes.Relay => new HybridNetwork(host, peerId, cfg.Username, direct: false, keys: keys),
                                _ => new HybridNetwork(host, peerId, cfg.Username, keys: keys)
                            }, peerId, keys, cfg.Username, () => settings.AskToJoin);
                        });
                        services.AddSingleton(sp => new MasterSwitch(
                            sp.GetRequiredService<SimClient>(),
                            sp.GetRequiredService<INetwork>(),
                            peerIdOverride ?? ConnectionConfig.Load().PeerId));
                        services.AddSingleton(sp => new PositionAuthority(
                            sp.GetRequiredService<SimClient>(),
                            sp.GetRequiredService<INetwork>(),
                            sp.GetRequiredService<MasterSwitch>(),
                            sp.GetRequiredService<Settings>(),
                            peerIdOverride ?? ConnectionConfig.Load().PeerId,
                            sp.GetRequiredService<BehaviorControlOverrideState>(),
                            sp.GetRequiredService<GsxTug>()));
                        services.AddSingleton<GsxTug>();
                        services.AddSingleton<Crew>();
                        services.AddSingleton<Checklist>();
                        services.AddSingleton<ReadyCheck>();
                        services.AddSingleton<Coordinator>();
                        services.AddSingleton<BehaviorControlOverrideState>();
                        services.AddSingleton<CrewSideState>();
                        services.AddSingleton<LocalJoystickService>();
                        services.AddSingleton<FenixSidestickProfileState>();
                        services.AddSingleton<FenixSidestickSessionState>();
                        services.AddSingleton<FenixSidestickCoordinator>();
                        services.AddSingleton<FenixSyncHelper>();
                        services.AddSingleton<FenixViewModel>();
                        services.AddSingleton<EnvironmentSync>();
                        services.AddSingleton<WeatherSync>();
                        services.AddSingleton<AircraftStateSync>();
                        services.AddSingleton<WeightSync>();
                        services.AddSingleton<HoppieSync>();
                        // Registers the sharing packets; constructed after Coordinator so the
                        // packet table is the same on every peer.
                        services.AddSingleton(sp =>
                        {
                            sp.GetRequiredService<Coordinator>();
                            return new ShareSwitch(peerIdOverride ?? ConnectionConfig.Load().PeerId,
                                sp.GetRequiredService<INetwork>());
                        });
                        services.AddSingleton<TrafficReceiver>();
                        services.AddSingleton<TrafficHost>();
                        services.AddSingleton<RadioVolume>();
                        services.AddSingleton<AtcHost>();
                        services.AddSingleton<AtcReceiver>();
                        services.AddSingleton<GsxSync>();
                        services.AddSingleton<AtcVoice>();
                        services.AddSingleton<CpdlcSync>();
                        services.AddSingleton<JetwaySync>();
                        services.AddSingleton(sp => new CrewCheck(sp.GetRequiredService<INetwork>(),
                            sp.GetRequiredService<Settings>(), peerIdOverride ?? ConnectionConfig.Load().PeerId));
                        services.AddSingleton(sp => new Walkaround(sp.GetRequiredService<SimTraffic>(),
                            sp.GetRequiredService<INetwork>(), peerIdOverride ?? ConnectionConfig.Load().PeerId));
                        services.AddSingleton<ShareViewModel>();
                        services.AddSingleton(sp =>
                        {
                            sp.GetRequiredService<ShareSwitch>();
                            sp.GetRequiredService<TrafficHost>();
                            sp.GetRequiredService<Checklist>();
                            sp.GetRequiredService<ReadyCheck>();
                            sp.GetRequiredService<GsxSync>();   // registers its packets: same order on every PC
                            sp.GetRequiredService<AtcVoice>();
                            sp.GetRequiredService<CpdlcSync>();
                            sp.GetRequiredService<JetwaySync>();
                            sp.GetRequiredService<FenixSidestickCoordinator>();   // its packets, whatever the aircraft
                            sp.GetRequiredService<CrewCheck>();   // last: registers its packet
                            var cfg = ConnectionConfig.Load();
                            var main = new MainViewModel(
                                peerIdOverride ?? cfg.PeerId,
                                cfg.Username,
                                sp.GetRequiredService<INetwork>(),
                                sp.GetRequiredService<SimClient>(),
                                sp.GetRequiredService<MasterSwitch>(),
                                sp.GetRequiredService<Coordinator>(),
                                sp.GetRequiredService<Updater>(),
                                sp.GetRequiredService<GitHubProfiles>(),
                                sp.GetRequiredService<PanelServer>(),
                                sp.GetRequiredService<ShareViewModel>(),
                                sp.GetRequiredService<EnvironmentSync>(),
                                sp.GetRequiredService<WeatherSync>(),
                                sp.GetRequiredService<AircraftStateSync>(),
                                sp.GetRequiredService<WeightSync>(),
                                sp.GetRequiredService<FenixViewModel>(),
                                sp.GetRequiredService<Crew>()
                            );
                            sp.GetRequiredService<HoppieSync>();   // its packets after all others
                            sp.GetRequiredService<Walkaround>();
                            // Not before: asked for earlier, it would register its packets out of order.
                            var environment = sp.GetRequiredService<EnvironmentSync>();
                            sp.GetRequiredService<GsxSync>().IsHost = () => environment.IsHost;
                            return main;
                        });
                    }
                    else
                    {
                        services.AddSingleton<DevelopViewModel>();
                    }
                },
                null)
            .RegisterReactiveUIViewsFromEntryAssembly()
            .WithInterFont()
            .LogToTrace();
    }
}

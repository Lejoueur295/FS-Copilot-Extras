namespace FsCopilot;

using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

/// <summary>
/// The app's persisted preferences: <c>settings.json</c> beside the executable, next to the
/// downloaded profiles in <c>Definitions/</c>. Loaded once at start; every change is saved
/// shortly after it happens. A file that cannot be read yields defaults, never a failure.
/// Serialisation is source-generated so trimming cannot remove what it needs.
/// </summary>
public sealed class Settings : IDisposable
{
    public static readonly string Path = System.IO.Path.Combine(AppContext.BaseDirectory, "settings.json");
    private static readonly TimeSpan SaveDelay = TimeSpan.FromMilliseconds(500);

    private readonly Lock _lock = new();
    private Timer? _pending;

    /// <summary>Exe name of the ATC app the user picked, or null for whichever known app is running.</summary>
    public string? AtcApp { get; set; }
    public double AtcVolume { get; set; } = 1.0;
    public bool AtcMuted { get; set; }
    // A350: ATC is heard through this pilot's own radio panel (receive switch and volume).
    public bool AtcSideVolume { get; set; } = true;
    // A350: the aircraft's position follows the pilot flying, and leaves a sim that keeps freezing.
    public bool PositionAuto { get; set; } = true;
    // The ATC app's own mixer level, and the last level FS Copilot set (-1: none), so a level left lowered by a
    // crash is never taken for the pilot's own.
    public float AtcAppMixer { get; set; } = -1;
    public float AtcAppMixerSet { get; set; } = -1;

    // Weather, time and pause are shared with the other pilot. Off: nothing of it's sent or taken here.
    public bool WeatherShare { get; set; } = true;
    public bool TimeShare { get; set; } = true;
    public bool PauseShare { get; set; } = true;
    // Pilots with the code are asked about before they get in. Passengers never are.
    public bool AskToJoin { get; set; }

    // GSX: a pick in one pilot's GSX menu is made in the other's too.
    public bool GsxShare { get; set; } = true;
    // GSX: the gate and the pushback (the GSX tab).
    public Simulation.GsxOptions? Gsx { get; set; }
    [JsonIgnore]
    public Simulation.GsxOptions GsxNow => Gsx ??= new Simulation.GsxOptions();

    // ATC: both pilots talk to the ATC app on the PC that shares ATC.
    public bool AtcTalk { get; set; } = true;
    // ATC: the ATC app's push-to-talk key (Windows virtual-key code), pressed for the other pilot.
    public int AtcPttKey { get; set; } = 0xA2;   // Left Ctrl
    // ATC: this pilot's push-to-talk: "key:VK" or "joy:JOYSTICK:BUTTON", empty = the ATC app's key.
    public string? AtcMyPtt { get; set; }
    // ATC: the virtual microphone's playback side, by name (default Steam Streaming Microphone).
    public string? AtcVirtualMic { get; set; }
    // ATC: hold the ATC app's push-to-talk key while the other pilot talks.
    public bool AtcPressForOther { get; set; } = true;
    // ATC: local port of BeyondATC Bridge's co-pilot link (BeyondATC on another PC).
    public int AtcBridgePort { get; set; } = 49561;
    // Intercom: the crew talks inside FS Copilot. Off until switched on.
    public Audio.IntercomMode Intercom { get; set; }
    // Intercom: push-to-talk, written like ATC's. Empty: none chosen yet.
    public string? IntercomPtt { get; set; }
    public double IntercomVolume { get; set; } = 1.0;
    // Intercom: the chosen devices. Empty: Windows' own.
    public string? IntercomMic { get; set; }
    public string? IntercomOutput { get; set; }
    // Intercom: what the loudspeakers play is taken out of the microphone.
    public bool IntercomNoEcho { get; set; } = true;
    // Intercom, open microphone: the loudness that opens it, in dB below full.
    public double IntercomOpensAt { get; set; } = -42;
    // CPDLC: the other pilot's aircraft gets BeyondATC's CPDLC messages too.
    public bool CpdlcShare { get; set; } = true;
    // Any aircraft: Hoppie goes through the host's PC for both aircraft. Off until asked for: it needs
    // administrator rights.
    public bool HoppieShare { get; set; }
    // iniBuilds dual jetways: move the other pilot's jetways too.
    public bool JetwayShare { get; set; } = true;
    // Fenix: this pilot's audio panels (ACP) are shared. Off: nothing is sent or taken, because Fenix can tie
    // those knobs to the volume of programs on this PC.
    public bool FenixAcpShare { get; set; }
    // The switches of an aircraft's file in Extras\ that this pilot changed: "aircraft|switch". Replaced, never
    // edited in place.
    public Dictionary<string, bool> Switches { get; set; } = new();
    public bool IsOn(Simulation.ExtraAircraft aircraft, Simulation.ExtraSwitch s) =>
        (Switches ?? []).TryGetValue($"{aircraft.Name}|{s.Name}", out var on) ? on : s.On;
    public void Turn(Simulation.ExtraAircraft aircraft, Simulation.ExtraSwitch s, bool on)
    {
        Switches = new(Switches ?? []) { [$"{aircraft.Name}|{s.Name}"] = on };
        Save();
    }

    // The window's last size, 0 before it was ever changed.
    public double WindowWidth { get; set; }
    public double WindowHeight { get; set; }
    public bool WindowMaximized { get; set; }

    // Always-on-top status box. Position in screen pixels, null until it was shown once.
    public bool Overlay { get; set; }
    public int? OverlayX { get; set; }
    public int? OverlayY { get; set; }
    public double OverlayWidth { get; set; } = 270;
    public double OverlayHeight { get; set; } = 48;

    // A350 EFB: this pilot's seat ("cpt" or "fo"), set on the EFB's preferred seat option, null leaves it alone.
    public string? Seat { get; set; }

    public static Settings Load()
    {
        try
        {
            if (!File.Exists(Path)) return new Settings();
            var json = File.ReadAllText(Path);
            var settings = JsonSerializer.Deserialize(json, SettingsContext.Default.Settings);
            if (settings is null) return new Settings();
            // Asked for on both PCs: only an aircraft's file can choose it now.
            if (settings.GsxNow.Pushback == Simulation.GsxPush.Shared) settings.GsxNow.Pushback = Simulation.GsxPush.OneTug;
            settings.AtcVolume = Math.Clamp(settings.AtcVolume, 0, 1);
            Log.Information("[Settings] Loaded {Path}", Path);
            return settings;
        }
        catch (Exception e)
        {
            Log.Warning(e, "[Settings] Could not read {Path}; using defaults", Path);
            return new Settings();
        }
    }

    /// <summary>Write soon. Several changes in quick succession become one write.</summary>
    public void Save()
    {
        lock (_lock)
        {
            _pending ??= new Timer(_ => Flush(), null, Timeout.Infinite, Timeout.Infinite);
            _pending.Change(SaveDelay, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>Write whatever is pending and stop the timer. For exit.</summary>
    public void Dispose()
    {
        Flush();
        lock (_lock) { _pending?.Dispose(); _pending = null; }
    }

    /// <summary>Write now. For exit, where a pending debounce would be lost.</summary>
    public void Flush()
    {
        lock (_lock)
        {
            _pending?.Change(Timeout.Infinite, Timeout.Infinite);
            try
            {
                var json = JsonSerializer.Serialize(this, SettingsContext.Default.Settings);
                var temp = Path + ".tmp";
                File.WriteAllText(temp, json);
                File.Move(temp, Path, overwrite: true);
            }
            catch (Exception e)
            {
                Log.Warning(e, "[Settings] Could not write {Path}", Path);
            }
        }
    }
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Settings))]
internal partial class SettingsContext : JsonSerializerContext;

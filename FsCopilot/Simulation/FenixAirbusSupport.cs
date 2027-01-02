namespace FsCopilot.Simulation;

public static class FenixAirbusSupport
{
    public const string SharedDefinitionName = "FNX_32X";
    public const string DisplayName = "Fenix A319 / A320 / A321";

    private static readonly string[] KnownNames =
    [
        "FNX_32X",
        "FNX_A319",
        "FNX_A320",
        "FNX_A321",
        "FENIX A319",
        "FENIX A320",
        "FENIX A321"
    ];

    public static bool IsSupportedAircraft(string? aircraftName)
    {
        if (string.IsNullOrWhiteSpace(aircraftName))
            return false;

        var normalized = aircraftName.Trim();
        if (KnownNames.Any(name => normalized.Equals(name, StringComparison.OrdinalIgnoreCase)))
            return true;

        // MSFS 2020 has a folder per variant, without the A: FNX_320_CFM_SL.
        if (normalized.StartsWith("FNX_3", StringComparison.OrdinalIgnoreCase) ||
            normalized.StartsWith("FNX_A3", StringComparison.OrdinalIgnoreCase))
            return true;

        return normalized.Contains("FENIX", StringComparison.OrdinalIgnoreCase) &&
               (normalized.Contains("A319", StringComparison.OrdinalIgnoreCase) ||
                normalized.Contains("A320", StringComparison.OrdinalIgnoreCase) ||
                normalized.Contains("A321", StringComparison.OrdinalIgnoreCase));
    }

    // What the Extras folder says about the Fenix.
    private static ExtraAircraft? File => ExtraAircraft.WithProgram("fenix");

    // The sticks you see. With the sidestick page on it moves them itself, off they go by the profile. They were left
    // out of the profile whatever the page said, so with it off nobody saw the other pilot's stick.
    public static bool IsStick(string name) => name.StartsWith("L:N_FC_SIDESTICK_", StringComparison.OrdinalIgnoreCase);

    // This PC's stick as the Fenix shows it, as axis events (-16383..16383, the other way round). A real joystick in
    // MSFS 2024 never shows up as an axis event, and the surfaces only go about half way at full stick.
    // Which side it moves is set in the Fenix tablet, so the side that moved last counts.
    internal sealed class OwnStick
    {
        private readonly double[] _roll = new double[2], _pitch = new double[2];
        private int _side;

        public void Set(string name, double value)
        {
            var side = name.Contains("_FO_", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            var axis = name.EndsWith("_BANK", StringComparison.OrdinalIgnoreCase) ? _roll : _pitch;
            lock (_roll)
            {
                if (axis[side] == value) return;
                axis[side] = value;
                _side = side;
            }
        }

        public void Clear()
        {
            lock (_roll) { Array.Clear(_roll); Array.Clear(_pitch); }
        }

        public (int Roll, int Pitch) Now
        {
            get { lock (_roll) return (Axis(_roll[_side]), Axis(_pitch[_side])); }
        }

        private static int Axis(double shown) => (int)Math.Round(Math.Clamp(shown / -1000, -1, 1) * 16383);
    }

    internal static readonly string[] Sticks =
    [
        "L:N_FC_SIDESTICK_CAPT_BANK", "L:N_FC_SIDESTICK_CAPT_PITCH", "L:N_FC_SIDESTICK_FO_BANK", "L:N_FC_SIDESTICK_FO_PITCH"
    ];

    // Left out of the profile: a priority button copied into the other cockpit takes the other pilot's stick away.
    private static readonly HashSet<string> Own = new(StringComparer.OrdinalIgnoreCase)
    {
        "L:S_FC_CAPT_INST_DISCONNECT", "L:S_FC_FO_INST_DISCONNECT"
    };

    // Weights go from the host to the others, after boarding.
    public static bool HasWeights(string? aircraft) => IsSupportedAircraft(aircraft) && File?.Weights == true;

    public static bool IsThrottle(string name) => File?.IsLever(name) == true;

    // A knob or button of one of the three audio panels (ACP): L:A_ASP_, L:S_ASP2_, L:S_ASP3_...
    public static bool IsAudioPanel(string name) =>
        File is { } f && ExtraAircraft.Listed(f.Program!.AudioPanels, name);

    // The profile of any aircraft, the three Fenix ones share theirs.
    public static Definitions LoadProfile(string aircraftName)
    {
        if (!IsSupportedAircraft(aircraftName)) return Definitions.Load(aircraftName);
        return Definitions.Load(SharedDefinitionName).Without(d => Own.Contains(d.Get));
    }

    public static string GetDefinitionProfileName(string? aircraftName) =>
        IsSupportedAircraft(aircraftName)
            ? SharedDefinitionName
            : aircraftName ?? string.Empty;
}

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

        return normalized.Contains("FENIX", StringComparison.OrdinalIgnoreCase) &&
               (normalized.Contains("A319", StringComparison.OrdinalIgnoreCase) ||
                normalized.Contains("A320", StringComparison.OrdinalIgnoreCase) ||
                normalized.Contains("A321", StringComparison.OrdinalIgnoreCase));
    }

    // What the Extras folder says about the Fenix.
    private static ExtraAircraft? File => ExtraAircraft.WithProgram("fenix");

    // Left out of the profile: the sticks have their own lane, and a priority button copied into the other cockpit
    // takes the other pilot's stick away.
    private static readonly HashSet<string> Own = new(StringComparer.OrdinalIgnoreCase)
    {
        "L:N_FC_SIDESTICK_CAPT_PITCH", "L:N_FC_SIDESTICK_CAPT_BANK", "L:N_FC_SIDESTICK_FO_PITCH", "L:N_FC_SIDESTICK_FO_BANK",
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

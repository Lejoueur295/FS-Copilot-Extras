namespace FsCopilot.Simulation;

using System.Globalization;

/// <summary>
/// Did the pilot switch the autopilot of an iniBuilds A340, A350 or A380, or did it drop by itself? Seen in the sim: the red button gives
/// disconnect type 1, everything else type 2. The button next to it pulses just before. Pushing the stick
/// gives 2 and no pulse, but the stick moves right after: it reads 0 for as long as the autopilot flies.
/// </summary>
internal static class AutopilotChange
{
    public const string OffType = "L:INI_AUTOPILOT_DISCONNECT_TYPE";
    private static readonly TimeSpan Press = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan StickTime = TimeSpan.FromMilliseconds(900);
    private const double StickMoved = 0.15;   // a hard push got there after 0.5 s
    private static readonly TimeSpan FromPeer = TimeSpan.FromSeconds(3);

    public static readonly string[] RedButtons = ["B:AIRLINER_SIDE_STICK_DISCO_CPT", "B:AIRLINER_SIDE_STICK_DISCO_FO", "L:AUTOPILOT_OFF_REQ"];   // the last one is the A340's

    public static readonly string[] Stick = ["A:YOKE X POSITION", "A:YOKE Y POSITION"];
    public static bool Pushed(double position) => Math.Abs(position) >= StickMoved;

    // All three recorded in flight.
    public static bool Fits(string aircraft) => aircraft.Contains("A350", StringComparison.OrdinalIgnoreCase) || aircraft.Contains("A340", StringComparison.OrdinalIgnoreCase) ||
        aircraft.Contains("inibuilds", StringComparison.OrdinalIgnoreCase) && aircraft.Contains("A380", StringComparison.OrdinalIgnoreCase);
    public static bool IsButton(string name) => name.Equals("L:INI_AP1_BUTTON", StringComparison.OrdinalIgnoreCase) || name.Equals("L:INI_AP2_BUTTON", StringComparison.OrdinalIgnoreCase);
    public static bool Is(string name) => name.Equals("L:INI_ap1_on", StringComparison.OrdinalIgnoreCase) || name.Equals("L:INI_ap2_on", StringComparison.OrdinalIgnoreCase);
    public static string Other(string name) => name.Contains('1') ? "L:INI_ap2_on" : "L:INI_ap1_on";
    public static string Button(string name) => name.Contains('1') ? "L:INI_AP1_BUTTON" : "L:INI_AP2_BUTTON";

    /// <param name="at">when it changed here</param>
    /// <param name="pressed">this pilot's last press of its button</param>
    /// <param name="pushed">it let go because this pilot pushed the stick</param>
    /// <param name="peerPressed">the other pilot's last press arriving here</param>
    public static bool ByPilot(bool on, object? offType, DateTime at, DateTime pressed, DateTime peerPressed, bool pushed = false)
    {
        if (at == DateTime.MinValue || (at - peerPressed).Duration() < FromPeer) return false;
        if (on) return true;   // it never comes on by itself
        double type;
        try { type = Convert.ToDouble(offType ?? 0, CultureInfo.InvariantCulture); } catch { type = 0; }
        return type == 1 || pushed || (at - pressed).Duration() < Press;
    }
}

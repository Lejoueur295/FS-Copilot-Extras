using System.Globalization;
using System.Text.RegularExpressions;
using FsCopilot.Simulation;

// The A220 profile's own calculations, against what the aircraft (1.0.14) showed in the simulator.
[Collection("Definitions folder")]
public class A220Tests
{
    private static readonly Definitions Profile = Definitions.Load(CopyProfile());

    internal static string CopyProfile() => CopyProfile("synaptic_a220", "modules/payload.yaml", "modules/fuel.yaml");

    // Puts a profile where the app looks for it. Several test runs may do this at once, so only when it changed.
    internal static string CopyProfile(string profile, params string[] modules)
    {
        var to = Path.Combine(AppContext.BaseDirectory, "Definitions");
        var from = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(from, "FsCopilot.sln"))) from = Path.GetDirectoryName(from)!;
        Directory.CreateDirectory(Path.Combine(to, "modules"));
        foreach (var f in modules.Prepend(profile + ".yaml"))
            for (var tries = 0; ; tries++)
                try
                {
                    var (a, b) = (Path.Combine(from, "Definitions", f), Path.Combine(to, f));
                    if (!File.Exists(b) || !File.ReadAllBytes(a).SequenceEqual(File.ReadAllBytes(b))) File.Copy(a, b, true);
                    break;
                }
                catch (IOException) when (tries < 50) { Thread.Sleep(50); }
        return profile;
    }

    private static Definition Line(string name) => Assert.Single(Profile, d => d.Get == name);
    private static string Set(string name, object value, object current) => Line(name).Set(value, current);

    // What the aircraft makes of the lever command: its lever angle, with this PC's calibration.
    private static double Angle(string command, int type, double idle, double reverseIdle, bool reversed)
    {
        if (command.Contains("REVERSE_THRUST_ON") && type != 0) reversed = true;
        if (command.Contains("REVERSE_THRUST_OFF")) reversed = false;
        var numbers = Regex.Match(command, @"if\{ ([\d.]+) \} els\{ (.*?) \} 16383");
        double N(string s) => double.Parse(s, CultureInfo.InvariantCulture);
        var own = numbers.Groups[2].Value;
        var part = N(Regex.Match(own, @"([\d.]+) \*").Groups[1].Value);
        if (type != 0)
        {
            var raw = N(numbers.Groups[1].Value);
            return reversed ? 0.1288 * (1 - raw) : 0.216 + 0.784 * raw;
        }
        var lever = own.Contains("Rev Idle") ? reverseIdle * part : idle + (1 - idle) * part;
        return lever < reverseIdle ? 0.1288 * lever / reverseIdle : lever <= idle ? 0.216 : 0.216 + 0.784 * (lever - idle) / (1 - idle);
    }

    [Theory]
    [InlineData(0.216)]
    [InlineData(0.5988)]
    [InlineData(1.0)]
    [InlineData(0.1288)]
    [InlineData(0.05)]
    [InlineData(0.0)]
    public void SameThrustWhateverTheCalibration(double angle)
    {
        foreach (var n in new[] { 1, 2 })
            foreach (var here in new[] { 0.216, 0.05, 0.9 })
            {
                var command = Set($"L:A22X Throttle {n} TLA", angle, here);
                Assert.True(command.Length < 199, $"{command.Length}: {command}");
                Assert.Contains($"THROTTLE{n}_SET", command);
                Assert.Equal(angle, Angle(command, 1, 0, 0, here < 0.2), 3);
                Assert.InRange(Angle(command, 0, 0.3, 0.2, false), angle - 0.003, angle + 0.003);
            }
    }

    [Fact]
    public void AReleasedButtonIsNoSecondPress()
    {
        foreach (var d in Profile.Where(d => d.Get.StartsWith("L:") && !d.Chased && d.SetText?.Contains("(>B:AIRLINER_") == true))
            Assert.False(Regex.IsMatch(d.Set(0.0, 0.0), @"\(>B:AIRLINER_(FCU|CTP_NAV|CTP_ACROSS|RSP_[LR]_|RSP_ISI|OVH_(CVR|MECH|COMPASS|FIRE_[LR]_Set))"), $"{d.Get}: {d.Set(0.0, 0.0)}");
        Assert.Equal("1 (>B:AIRLINER_FCU_CHRONO_1_Set)", Set("L:A22X L Chrono", 1.0, 0.0));
    }

    [Fact]
    public void KnobsAreClickedTheRightWay()
    {
        Assert.Contains("INC", Set("A:AUTOPILOT HEADING LOCK DIR", 5.0, 350.0));
        Assert.Contains("DEC", Set("A:AUTOPILOT HEADING LOCK DIR", 350.0, 5.0));
        Assert.Contains("DEC", Set("A:AUTOPILOT VERTICAL HOLD VAR", 500.0, 400.0));   // the wheel: INC is nose down
        Assert.Equal("(>K:AP_ALT_VAR_INC)", Set("A:AUTOPILOT ALTITUDE LOCK VAR", 3000.0, 2100.0));
        Assert.Contains("Altitude Fine", Set("A:AUTOPILOT ALTITUDE LOCK VAR", 2500.0, 2100.0));
        Assert.StartsWith("(L:A22X L Altimeter HPA) if{ 3 } els{ 10 }", Set("A:KOHLSMAN SETTING MB:1", 1016.5625, 1013.1875));
        Assert.Equal("", Set("A:KOHLSMAN SETTING MB:1", 1013.25, 1013.1875));
        Assert.Equal("1 (>L:A22X R Altimeter STD)", Set("A:KOHLSMAN SETTING STD:2", 1.0, 0.0));
        Assert.Equal("1 (>L:A22X R Altimeter Set)", Set("A:KOHLSMAN SETTING STD:2", 0.0, 1.0));
    }

    [Fact]
    public void EveryLineGivesACommandTheBridgeTakes()
    {
        Assert.True(Profile.Count > 400);
        Assert.Contains("efbA220_2", Profile.Pointer);
        foreach (var d in Profile.Where(d => d.SetText is not null))
            foreach (var (v, c) in new[] { (0.0, 0.0), (1.0, 0.0), (0.0, 1.0), (1013.0, 990.0) })
                Assert.True(d.Set(v, c).Length < 199, d.Get);
        Assert.Equal(Profile.Count, Profile.Select(d => d.Get).Distinct().Count());   // a name twice would be shared twice
        foreach (var d in Profile.Where(d => d.When is not null))
            Assert.Contains(Profile, o => o.Get == d.When!.Split('=')[0].Trim());
    }

    [Fact]
    public void TheExtrasFileOnlyNamesWhatTheProfileHas()
    {
        var from = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(from, "FsCopilot.sln"))) from = Path.GetDirectoryName(from)!;
        var file = File.ReadAllText(Path.Combine(from, "Extras", "synaptic-a220.yaml"));
        foreach (Match m in Regex.Matches(file, @"L:A22X (Throttle|ACP|Tx)[^,\]\n]*")) Assert.Contains(Profile, d => d.Get == m.Value.Trim());
        foreach (Match m in Regex.Matches(file, @"L:A22X [LR] Sidestick[^,\]\n]*")) Assert.DoesNotContain(Profile, d => d.Get == m.Value.Trim());
    }
}

using FsCopilot.Simulation;

// The C-17 profile's own calculations, against what the aircraft showed in the simulator.
[Collection("Definitions folder")]
public class C17Tests
{
    private static readonly Definitions Profile = Definitions.Load(A220Tests.CopyProfile("microsoft-aircraft-c17", "modules/payload.yaml"));

    private static string Set(string name, object value, object current) => Assert.Single(Profile, d => d.Get == name).Set(value, current);

    [Theory]
    [InlineData("L:LEFT_MINIMUMS", 230, 200, 3, "UP")]
    [InlineData("L:RIGHT_MINIMUMS", 200, 220, 2, "DOWN")]
    [InlineData("L:LEFT_MINIMUMS", 1000, 0, 5, "UP")]
    public void MinimumsAreTurnedTowardsTheValue(string name, double value, double current, int clicks, string way)
    {
        var command = Set(name, value, current);
        Assert.Equal(clicks, command.Split($"_{way})").Length - 1);
        Assert.True(command.Length < 199, command);
    }

    [Theory]
    [InlineData(1, "COM")]
    [InlineData(4, "NAV")]
    [InlineData(101, "XPDR")]
    [InlineData(104, "HF")]
    public void RadioPageByItsKey(double page, string key)
    {
        Assert.Equal($"(>H:COMNAV_SELECT_PAGE_{key})", Set("L:ACTIVE_COMNAV_PAGE_ID", page, 0));
        Assert.Equal($"(>H:COMNAV_SELECT_PAGE_RIGHT_{key})", Set("L:ACTIVE_COMNAV2_PAGE_ID", page, 0));
    }

    [Fact]
    public void DoorsOpenAndClose()
    {
        Assert.Equal("1 (>L:C17_EFB_Door_Ramp_Trigger)", Set("L:door_cargo_lower", 0.6, 0));
        Assert.Equal("2 (>L:C17_EFB_Door_Ramp_Trigger)", Set("L:door_cargo_lower", 0, 1));
    }

    // B:ENGINE_THROTTLE_n_Set puts the engine at full thrust, the levers may only go by their position.
    [Fact]
    public void NoThrottleControlIsEverSet() => Assert.DoesNotContain(Profile, d => d.Get.StartsWith("B:ENGINE_THROTTLE") || d.Get.StartsWith("B:HANDLING_"));

    // Every _Set of these buttons is a press, also with the value it already has: only pressed where the real
    // state differs.
    [Theory]
    [InlineData("L:MCP_HDG_HOLD", "INSTRUMENT_MCP_HDG_HOLD")]
    [InlineData("L:MCP_ALT_HOLD", "INSTRUMENT_MCP_ALT_HOLD")]
    [InlineData("A:AUTOPILOT THROTTLE ARM", "INSTRUMENT_MCP_ATS")]
    public void ModeButtonsArePressedOnlyWhereTheyDiffer(string name, string button)
    {
        Assert.Equal($"({name}, Bool) 1 != if{{ 1 (>B:{button}_Set) }}", Set(name, 1.0, 0.0));
        Assert.Equal($"({name}, Bool) 0 != if{{ 1 (>B:{button}_Set) }}", Set(name, 0.0, 1.0));
        Assert.DoesNotContain(Profile, d => d.Get == "B:" + button);
    }

    [Fact]
    public void KnobsByTheirRealPosition()
    {
        Assert.Equal("1 (>B:INSTRUMENT_CPT_FMC_BRT_KNOB_Set)", Set("L:CPT_FMC_BRT_KNOB", 2.0, 0.0));
        Assert.Equal("3 (>B:AIRLINER_KNOB_COLLISION_Set)", Set("L:OH_collision_knob", 3.0, 0.0));
        Assert.Equal("0 (>B:INSTRUMENT_KFT_LEFT_Set)", Set("L:KFT_LEFT", 0.0, 1.0));
    }
}

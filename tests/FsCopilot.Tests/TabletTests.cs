namespace FsCopilot.Tests;

using System.Text.Json;
using FsCopilot.Connection;

public class TabletTests
{
    [Theory]
    [InlineData("panel", "RangeArcs", 1, 0, "JS2WASM_PNL_RangeArcs", 1)]
    [InlineData("failure", "EMDP1Overheat", 1, 0, "JS2WASM_FAIL_EMDP1Overheat", 1)]
    [InlineData("ground_support", "GND_Chocks_NLG_Display_Staus", 1, 0, "JS2WASM_GND_Chocks_NLG", 0)]
    [InlineData("ground_support", "GND_Cover_TAT_Dispplay_Staus", 0, 1, "JS2WASM_GND_Cover_TAT", 0)]
    [InlineData("ground_support", "GND_CART_ELEC_Staus", 1, 0, "JS2WASM_GND_CART_ELEC", 0)]
    [InlineData("ground_support", "SERVICE_AC_Door", 1, 0, "JS2WASM_GND_AC_Door", 0)]
    [InlineData("ground_support", "GND_Pin_Gear_C", 1, 0, "JS2WASM_GND_Pin_Gear_C", 0)]
    [InlineData("door", "DOOR_L_FWD_Command", 1, 0, "JS2WASM_DOOR_L_FWD", 0)]
    [InlineData("door", "DOOR_L_FWD_Armed", 1, 0, "JS2WASM_DOOR_L_FWD", 3)]
    [InlineData("door", "DOOR_L_FWD_Armed", 0, 1, "JS2WASM_DOOR_L_FWD", 4)]
    public void PressesWhatTheTabletPresses(string group, string name, double value, double now, string command, double sent)
    {
        var c = Tablet.Command(group, name, value, now);
        Assert.Equal((command, sent), (c!.Value.Name, c.Value.Value));
    }

    [Fact]
    public void NothingToPressWhenItIsThereAlready()
    {
        Assert.Null(Tablet.Command("door", "DOOR_L_FWD_Command", 1d, 1d));
        Assert.Null(Tablet.Command("door", "DOOR_L_FWD_Command", 1d, null));      // not known yet
        Assert.Null(Tablet.Command("failure", "EMDP1Overheat", 2d, 0d));          // waits for its own time
    }

    [Fact]
    public void ReadsAWindow()
    {
        Assert.Equal(280, Tablet.Digits([2, 8, 0]));
        Assert.Equal(78, Tablet.Digits([11, 7, 8]));
        Assert.Equal(0, Tablet.Digits([0, 0, 0]));
        Assert.Equal(-500, Tablet.Digits([10, 11, 5, 0, 0]));
        Assert.Equal(750, Tablet.Digits([14, 7, 5, 0]));
        Assert.Null(Tablet.Digits([14, 14, 14]));
        Assert.Null(Tablet.Digits([11, 11, 11]));
    }

    [Fact]
    public void TheMessageIsWhatThePageSends()
    {
        var m = Tablet.Message("JS2WASM_PNL_IRS_Second", 35, "");
        Assert.StartsWith("42[", m);
        using var d = JsonDocument.Parse(m[2..]);
        Assert.Equal("send_message", d.RootElement[0].GetString());
        Assert.Equal(35, d.RootElement[1].GetProperty("value1").GetDouble());
        Assert.Equal("", d.RootElement[1].GetProperty("value4").GetString());
        Assert.Equal(17, d.RootElement[1].EnumerateObject().Count());
    }

    [Fact]
    public void AFlameOutAtV1IsOnlySentWhenItDiffers()
    {
        const string name = "No1EngineFlameOutAtV1";
        Assert.Null(Tablet.Command("failure", name, 0d, 0d));
        Assert.Null(Tablet.Command("failure", name, 0d, null));
        Assert.Equal(new Tablet.Order("JS2WASM_FAIL_" + name, 1, "", true), Tablet.Command("failure", name, 1d, 0d));
        Assert.Equal(new Tablet.Order("JS2WASM_FAIL_" + name, 0, "", true), Tablet.Command("failure", name, 0d, 1d));
    }
}

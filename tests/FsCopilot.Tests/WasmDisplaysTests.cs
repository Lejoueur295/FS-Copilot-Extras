namespace FsCopilot.Tests;

using System.Linq;
using FsCopilot.Connection;
using FsCopilot.Simulation;
using Xunit;

// Displays drawn by the aircraft's own program, from the Extras file alone.
public class WasmDisplaysTests
{
    private static ExtraAircraft Read(string screens) => ExtraAircraft.Parse("name: New Jet\naircraft: my-new-jet\nscreens:\n" + screens, "test.yaml");

    private static ScreenEvent Seen(int panel, string gauge) =>
        new("info", gauge.Length > 0 ? $"VCockpit{panel}:WasmInstrument:{gauge}" : $"VCockpit{panel}:TABLET", 0, 0, 100, 100, false, "", "", gauge, "", 1);

    [Fact]
    public void YesIsEveryDisplay()
    {
        var a = Read("  wasm: yes\n");
        Assert.Empty(a.Problems);
        Assert.True(a.Screens!.Draws("DU#1") && a.Screens.Draws("ISIS#12"));
        Assert.False(a.Screens.Draws("TABLET"));
        Assert.False(a.Screens.Draws("WasmInstrument"));
        Assert.False(a.Screens.Draws("DU_A350_4"));
        Assert.Empty(Read("  wasm: no\n").Screens!.Wasm);
        Assert.False(Read("  mouse: [X]\n").Screens!.Draws("DU#1"));
    }

    [Fact]
    public void NamesOrALineEach()
    {
        var names = Read("  wasm: [DU, ISIS]\n");
        Assert.Empty(names.Problems);
        Assert.True(names.Screens!.Draws("du#3") && names.Screens.Draws("ISIS#1"));
        Assert.False(names.Screens.Draws("HUD#1"));

        var a = Read("  wasm:\n    - gauge: DU\n      numbers: [2, 3]\n      page: L:PAGE_{number}\n    - gauge: ISIS\n      hover: no\n");
        Assert.Empty(a.Problems);
        Assert.False(a.Screens!.Draws("DU#1"));
        Assert.True(a.Screens.Draws("DU#2"));
        var got = WasmDisplays.Pick(a.Screens.Wasm, Screens.Ordered([Seen(9, "DU"), Seen(4, "DU"), Seen(12, "DU"), Seen(5, "ISIS"), Seen(6, "")]));
        Assert.Equal(new WasmDisplay("DU#2", "L:PAGE_2", true), got["VCockpit9:WasmInstrument:DU"]);
        Assert.Equal(new WasmDisplay("DU#3", "L:PAGE_3", true), got["VCockpit12:WasmInstrument:DU"]);
        Assert.Equal(new WasmDisplay("ISIS#1", null, false), got["VCockpit5:WasmInstrument:ISIS"]);
        Assert.Equal(3, got.Count);
    }

    // Panel numbers aren't the same on two PCs, the names must be.
    [Fact]
    public void TheSameNamesOnBothPcs()
    {
        var a = Read("  wasm: yes\n").Screens!.Wasm;
        var one = WasmDisplays.Pick(a, Screens.Ordered([Seen(12, "DU"), Seen(9, "DU"), Seen(30, "HUD")]));
        var two = WasmDisplays.Pick(a, Screens.Ordered([Seen(77, "HUD"), Seen(41, "DU"), Seen(105, "DU")]));
        Assert.Equal("DU#1", one["VCockpit9:WasmInstrument:DU"].Key);
        Assert.Equal("DU#1", two["VCockpit41:WasmInstrument:DU"].Key);
        Assert.Equal(one.Values.Select(x => x.Key).Order(), two.Values.Select(x => x.Key).Order());
    }

    [Fact]
    public void KnowsWhenOneIsMissing()
    {
        var a = Read("  wasm:\n    - gauge: DU\n      numbers: [1, 3]\n").Screens!.Wasm;
        Assert.False(WasmDisplays.Complete(a, Screens.Ordered([Seen(1, "DU"), Seen(2, "DU")])));
        Assert.True(WasmDisplays.Complete(a, Screens.Ordered([Seen(1, "DU"), Seen(2, "DU"), Seen(3, "DU")])));
        Assert.False(WasmDisplays.Complete(Read("  wasm: yes\n").Screens!.Wasm, Screens.Ordered([Seen(1, "")])));
    }

    [Fact]
    public void TheListForTheLog()
    {
        Assert.Equal("DU (2), ISIS (1)", WasmDisplays.List(Screens.Ordered([Seen(5, "ISIS"), Seen(1, "DU"), Seen(2, "DU"), Seen(3, "")])));
        Assert.Null(WasmDisplays.List(Screens.Ordered([Seen(3, "")])));
    }

    // The C919: a click lands where this PC's own mouse is, so only the mouse may be shared.
    [Fact]
    public void TheMouseOnly()
    {
        var a = Read("  wasm:\n    - gauge: IDU\n      clicks: no\n    - gauge: \"*\"\n");
        Assert.Empty(a.Problems);
        Assert.False(a.Screens!.Draws("IDU#1"));
        Assert.True(a.Screens.Draws("ISI#1"));
        var got = WasmDisplays.Pick(a.Screens.Wasm, Screens.Ordered([Seen(1, "IDU"), Seen(2, "ISI"), Seen(3, "data") with { W = 1, H = 1 }]));
        Assert.Equal([new WasmDisplay("IDU#1", null, true, false), new WasmDisplay("ISI#1", null, true)], got.Values);
        Assert.Equal("ISI (1)", WasmDisplays.List(Screens.Ordered([Seen(2, "ISI"), Seen(3, "data") with { W = 1, H = 1 }])));
    }

    // follow: the display's own cursor goes along with the other pilot's mouse. Off unless asked for.
    [Fact]
    public void TheCursorFollows()
    {
        var a = Read("  wasm:\n    - {gauge: DU_Lower, follow: yes}\n    - gauge: DU_Upper\n    - {gauge: HUD, follow: no}\n");
        Assert.Empty(a.Problems);
        Assert.True(a.Screens!.Draws("DU_Lower#1"));
        var got = WasmDisplays.Pick(a.Screens.Wasm, Screens.Ordered([Seen(1, "DU_Lower"), Seen(2, "DU_Upper"), Seen(3, "HUD")]));
        Assert.Equal([true, false, false], got.Values.Select(x => x.Follow));
        Assert.DoesNotContain(Read("  wasm: yes\n").Screens!.Wasm, x => x.Follow);
    }

    // The light under LWR CTR or INBD says whose cursor it is. An inboard display has only one side's.
    [Fact]
    public void TheLightSaysWhose()
    {
        var a = Read("  wasm:\n    - {gauge: DU_Lower, captain: L:A, first_officer: L:B}\n    - {gauge: DU_LeftInboard, captain: L:C}\n");
        Assert.Empty(a.Problems);
        var got = WasmDisplays.Pick(a.Screens!.Wasm, Screens.Ordered([Seen(1, "DU_Lower"), Seen(2, "DU_LeftInboard")]));
        Assert.Equal([("L:A", "L:B"), ("L:C", null)], got.Values.Select(x => (x.Captain!, x.FirstOfficer)));
        Assert.Contains("light", Assert.Single(Read("  wasm:\n    - {gauge: DU, captain: LIGHT}\n").Problems));
    }

    // The PMDG 777 has its three CDUs on one page: the bridge calls the second ...:CDUScreen~2.
    [Fact]
    public void SameNameOnOnePage()
    {
        var one = Seen(2, "CDUScreen");
        var a = Read("  wasm: [CDUScreen]\n");
        var got = WasmDisplays.Pick(a.Screens!.Wasm, Screens.Ordered([one with { Instrument = one.Instrument + "~3" }, one, one with { Instrument = one.Instrument + "~2" }]));
        Assert.Equal("CDUScreen#1", got[one.Instrument].Key);
        Assert.Equal("CDUScreen#2", got[one.Instrument + "~2"].Key);
        Assert.Equal("CDUScreen#3", got[one.Instrument + "~3"].Key);
    }

    [Fact]
    public void MistakesAreSaid()
    {
        Assert.Contains(Read("  wasm:\n    - numbers: [1]\n").Problems, p => p.Contains("gauge:"));
        Assert.Contains(Read("  wasm:\n    - gauge: DU\n      numbers: [one]\n").Problems, p => p.Contains("whole numbers"));
        Assert.Contains(Read("  wasm:\n    - gauge: DU\n      page: PAGE\n").Problems, p => p.Contains("L:NAME"));
        Assert.Contains(Read("  wasm:\n    - gage: DU\n").Problems, p => p.Contains("Is it 'gauge'?"));
    }

    // The A350 and A380 stay as they are: named by screens.yaml, not by this.
    [Fact]
    public void TheAirbusesDontUseIt() =>
        Assert.All(new[] { "inibuilds-aircraft-a350", "inibuilds-a380" }, x => Assert.Empty(ExtraAircraft.For(x)?.Screens?.Wasm ?? []));
}

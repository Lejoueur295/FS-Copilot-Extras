namespace FsCopilot.Tests;

using FsCopilot.Connection;
using FsCopilot.Simulation;

public class TypedPageTests
{
    private static PointerEvent Key(int n, string page) =>
        new("DU_A350_4", 1, 7, 0, PointerKind.Press, 241, (ushort)n, 0, -1, -1, -1, -1, PointerEvent.NoPath, page);

    [Fact] public void A_typed_key_names_its_mfd()
    {
        Assert.Equal(1, ReplayOrder.TypedOn(Key(21, "m1:4")));
        Assert.Equal(2, ReplayOrder.TypedOn(Key(21, "m2:4")));
        Assert.Equal(0, ReplayOrder.TypedOn(Key(21, "")));
        Assert.Equal(0, ReplayOrder.TypedOn(Key(54, "m1:4")));
    }
    [Fact] public void The_log_shows_the_page() => Assert.EndsWith("key L (captain's) on m1:4", ReplayOrder.Name(Key(21, "m1:4")));
}

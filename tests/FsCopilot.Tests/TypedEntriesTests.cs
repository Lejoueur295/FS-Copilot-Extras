namespace FsCopilot.Tests;

using System.Linq;
using FsCopilot.Connection;
using FsCopilot.Simulation;
using Xunit;

public class TypedEntriesTests
{
    private const string Du = "DU_A350_4";
    private static PointerEvent Click(string page = "m1:4", string key = Du) =>
        new(key, 1, 7, 0, PointerKind.Press, 0, 90, 500, .2f, .3f, .2f, .3f, PointerEvent.NoPath, page);
    private static PointerEvent Key(int n, string page = "m1:4") =>
        new(Du, 1, 7, 0, PointerKind.Press, 241, (ushort)n, 50, -1, -1, -1, -1, PointerEvent.NoPath, page);
    private static TypedEntries Type(params PointerEvent[] all) { var t = new TypedEntries(); foreach (var e in all) t.Add(e); return t; }

    [Fact] public void A_field_is_typed_again_with_its_click_and_keys()
    {
        var t = Type(Click(), Key(21), Key(15));
        t.Made("destination", t.Current);          // the value changes before ENTER
        Assert.Empty(t.Again("destination"));      // not finished
        t.Add(Key(TypedEntries.Enter));
        var again = t.Again("destination");
        Assert.Equal([90, 21, 15, 39], again.Select(e => (int)e.HoldMs));
        Assert.Equal(0, again[0].GapMs);
    }

    [Fact] public void What_comes_after_does_not_change_a_finished_field()
    {
        var t = Type(Click(), Key(21), Key(TypedEntries.Enter));
        t.Made("destination", t.Current);
        t.Add(Click("m1:5")); t.Add(Key(3)); t.Add(Key(TypedEntries.Enter));
        Assert.Equal(3, t.Again("destination").Length);
        Assert.Equal("m1:4", t.Again("destination")[0].Extra);
    }

    [Fact] public void Only_whole_entries_with_their_own_click_count()
    {
        Assert.Null(Type(Click(), Key(21), Key(TypedEntries.Escape)).Current);
        Assert.Null(Type(Click(), Key(21), Key(TypedEntries.Enter), Key(5)).Current);   // the next field, no click
        Assert.Null(Type(Click(), Key(21, "m2:4")).Current);                            // typed on the other MFD
        Assert.Null(Type(Click(""), Key(21)).Current);                                  // no page known
        Assert.NotNull(Type(Click(), Key(21), Click("x", "iniEfbA350")).Current);       // a tablet tap in between
    }

    [Fact] public void A_field_cleared_by_another_entry_is_forgotten_but_a_shorter_text_is_not()
    {
        var t = Type(Click(), Key(21), Key(TypedEntries.Enter));
        var first = t.Current;
        t.Made("flight number", first);
        t.Made("flight number", first, emptied: true);
        Assert.Equal(3, t.Again("flight number").Length);
        t.Add(Click()); t.Add(Key(4));
        t.Made("flight number", t.Current, emptied: true);
        Assert.Empty(t.Again("flight number"));
    }

    [Fact] public void A_field_that_was_not_typed_is_forgotten()
    {
        var t = Type(Click(), Key(21), Key(TypedEntries.Enter));
        t.Made("destination", t.Current);
        t.Made("destination", null);
        Assert.Empty(t.Again("destination"));
    }
}

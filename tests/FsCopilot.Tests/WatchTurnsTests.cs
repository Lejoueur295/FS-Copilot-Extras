using FsCopilot.Connection;
using Xunit;

namespace FsCopilot.Tests;

public class WatchTurnsTests
{
    private readonly WatchTurns _turns = new();
    private readonly DateTime _t = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void EachIsAskedInItsTurnAndThenRests()
    {
        _turns.Add("B:A", "Number"); _turns.Add("B:B", "Number"); _turns.Add("b:a", "Number");
        Assert.Equal(("B:A", "Number", true), _turns.Next(_t));
        Assert.Equal(("B:B", "Number", true), _turns.Next(_t));
        Assert.Null(_turns.Next(_t.AddMilliseconds(500)));
        Assert.Equal("B:A", _turns.Next(_t.AddSeconds(1))!.Value.Name);
    }

    [Fact]
    public void WithoutAnAnswerItIsAskedAfresh()
    {
        _turns.Add("B:A", "Number"); _turns.Add("B:B", "Number");
        _turns.Next(_t); _turns.Next(_t);
        _turns.Answered("B:A");
        Assert.Equal(("B:B", "Number", true), _turns.Next(_t.AddSeconds(2)));    // still silent: first
        Assert.Equal(("B:A", "Number", false), _turns.Next(_t.AddSeconds(2)));   // only said again
    }

    [Fact]
    public void NobodyListensAnyMore()
    {
        _turns.Add("B:A", "Number");
        Assert.False(_turns.Remove("B:A"));
        Assert.Null(_turns.Next(_t));
    }
}

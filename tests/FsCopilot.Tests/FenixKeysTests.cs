using System.Text.Json;
using FenixSync;

namespace FsCopilot.Tests;

// MCDU keys after the helper on this PC started again in the middle of a session.
public class FenixKeysTests
{
    private sealed class Cockpit : ISim, IFenix
    {
        public readonly List<string> Keys = [];
        public Action<int, string, int>? LocalKey { set { } }
        public void Press(int cdu, string key, int holdMs) => Keys.Add(key);
        public void CancelQueued() { }
        public bool Busy => false;
        public void Write(string name, string type, string value) { }
    }

    private static (Cockpit Here, Engine Engine, List<Engine.Msg> Sent) New()
    {
        var here = new Cockpit();
        var sent = new List<Engine.Msg>();
        long now = 100000;
        return (here, new Engine("here", here, here, (s, _) => sent.Add(JsonSerializer.Deserialize<Engine.Msg>(s)!), _ => { }, () => now, () => now), sent);
    }
    private static string Key(long n, string key) => JsonSerializer.Serialize(new Engine.Msg { T = "K", Id = "there", N = n, C = 1, K = key, H = 100, S = 1000 + n });

    [Theory]
    [InlineData("X")]
    [InlineData("B")]
    public void Keys_arrive_after_a_restart_whatever_message_came_first(string first)
    {
        var (_, engine, sent) = New();
        engine.OnMessage(JsonSerializer.Serialize(new Engine.Msg { T = first, Id = "there", S = 1 }));
        engine.OnMessage(Key(57, "A"));
        engine.OnMessage(Key(58, "B"));
        Assert.Equal(58, sent.Last(m => m.T == "A").N);      // both taken; without that the other PC repeats them for ever
    }

    [Fact]
    public void A_key_that_is_missing_is_still_waited_for()
    {
        var (_, engine, sent) = New();
        engine.OnMessage(JsonSerializer.Serialize(new Engine.Msg { T = "T", Id = "there", N = 56 }));
        engine.OnMessage(Key(58, "B"));
        Assert.Equal(56, sent.Last(m => m.T == "A").N);
        engine.OnMessage(Key(57, "A"));
        Assert.Equal(58, sent.Last(m => m.T == "A").N);
    }
}

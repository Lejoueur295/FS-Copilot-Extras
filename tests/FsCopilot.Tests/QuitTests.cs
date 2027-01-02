namespace FsCopilot.Tests;

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using FsCopilot.Network;
using FsCopilot.Simulation;
using Splat;

[Collection("Splat's locator")]
public class QuitTests
{
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

    [Fact]
    public void A_step_that_hangs_is_left_behind_and_the_next_ones_run()
    {
        var quit = new Quit(TimeSpan.FromSeconds(10));
        var done = new List<string>();
        var took = Stopwatch.StartNew();
        Assert.False(quit.Step("hangs", TimeSpan.FromMilliseconds(300), () => Thread.Sleep(Timeout.Infinite)));
        Assert.True(quit.Step("fails", Second, () => throw new InvalidOperationException()));
        Assert.True(quit.Step("works", Second, () => done.Add("works")));
        Assert.Equal(["works"], done);
        Assert.InRange(took.Elapsed.TotalSeconds, 0.25, 3);
    }

    [Fact]
    public void When_every_step_hangs_the_time_for_all_holds_and_each_still_gets_its_turn()
    {
        var quit = new Quit(Second);
        var started = 0;
        var took = Stopwatch.StartNew();
        for (var i = 0; i < 6; i++)
            quit.Step($"{i}", Second, () => { Interlocked.Increment(ref started); Thread.Sleep(Timeout.Infinite); });
        Assert.Equal(6, started);
        Assert.InRange(took.Elapsed.TotalSeconds, 1, 1 + 5 * Quit.Least.TotalSeconds + 1.5);
    }

    [Theory]
    [InlineData(false, 0)]   // the login or the setup window was closed
    [InlineData(true, 1)]
    public void Closing_makes_no_session_that_was_not_there(bool session, int asked)
    {
        var made = new ConcurrentDictionary<Type, int>();
        void Count<T>() => Locator.CurrentMutable.Register(() => { made.AddOrUpdate(typeof(T), 1, (_, n) => n + 1); return null; }, typeof(T));
        Count<Coordinator>();
        Count<HoppieSync>();
        Count<GsxSync>();
        Count<INetwork>();
        // Not made the usual way: that needs the window's thread.
        var app = (App)RuntimeHelpers.GetUninitializedObject(typeof(App));
        typeof(App).GetField("_appCts", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(app, new CancellationTokenSource());
        app._session = session;
        app.Leave([]);
        foreach (var part in new[] { typeof(Coordinator), typeof(HoppieSync), typeof(GsxSync), typeof(INetwork) })
            Assert.Equal(asked, made.GetValueOrDefault(part));
    }
}

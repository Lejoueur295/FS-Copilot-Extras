namespace FsCopilot.Tests;

using System.Collections.Concurrent;
using System.Reactive.Subjects;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography.X509Certificates;
using FsCopilot.Connection;
using FsCopilot.Simulation;
using Xunit.Abstractions;

// Hoppie made on the window's thread with an aircraft already loaded. The certificate is refused here: nothing in Windows is
// touched, no port is opened.
public class HoppieStartTests(ITestOutputHelper output)
{
    private const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Instance;

    // The window's thread: what is posted to it waits until it's free again.
    private sealed class Window : SynchronizationContext
    {
        private readonly ConcurrentQueue<(SendOrPostCallback, object?)> _waiting = new();
        public override void Post(SendOrPostCallback d, object? state) => _waiting.Enqueue((d, state));

        public static bool Runs(Action work, TimeSpan limit)
        {
            var thread = new Thread(() => { SetSynchronizationContext(new Window()); work(); }) { IsBackground = true };
            thread.Start();
            return thread.Join(limit);
        }
    }

    private static T Bare<T>(params (string Field, object Value)[] set) where T : class
    {
        var made = (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
        foreach (var (field, value) in set) typeof(T).GetField(field, Hidden)!.SetValue(made, value);
        return made;
    }

    private static HoppieSync Make(string? aircraft)
    {
        HoppieSync.Trusted = () => throw new InvalidOperationException("no certificate in a test");
        var consumer = Bare<SimConnectConsumer>(("_aircraft", new BehaviorSubject<string?>(aircraft)));
        return new HoppieSync(new PretendNet(), Bare<EnvironmentSync>(), Bare<SimClient>(("_consumer", consumer)), new Settings { HoppieShare = true });
    }

    [Fact]
    public void Made_with_an_aircraft_loaded_the_windows_thread_stays_free()
    {
        var stuck = 0;
        for (var i = 0; i < 20; i++)
            if (!Window.Runs(() => Make("A350"), TimeSpan.FromSeconds(3))) stuck++;
        output.WriteLine($"{stuck} of 20 stuck");
        Assert.Equal(0, stuck);
    }

    [Fact]
    public void Starting_on_the_windows_thread_comes_back()
    {
        var hoppie = Make(null);
        Assert.True(Window.Runs(() => typeof(HoppieSync).GetMethod("Start", Hidden)!.Invoke(hoppie, null), TimeSpan.FromSeconds(10)));
        hoppie.Dispose();
    }
}

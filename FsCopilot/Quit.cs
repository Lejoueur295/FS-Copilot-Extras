namespace FsCopilot;

using System.Diagnostics;
using System.Runtime.InteropServices;

/// <summary>
/// The clean-up when the app closes. Each step has a thread of its own and a limit: one that hangs is left behind and the
/// next ones still run. Once the time for all of them is used up, the rest get <see cref="Least"/> each.
/// </summary>
internal sealed class Quit(TimeSpan all)
{
    internal static readonly TimeSpan Least = TimeSpan.FromMilliseconds(250);
    private readonly Stopwatch _since = Stopwatch.StartNew();

    /// <returns>False: it hangs.</returns>
    public bool Step(string name, TimeSpan limit, Action work)
    {
        var left = all - _since.Elapsed;
        if (left < limit) limit = left > Least ? left : Least;
        var thread = new Thread(() =>
        {
            try { work(); }
            catch (Exception e) { Log.Error(e, "[Exit] {Step} failed", name); }
        }) { IsBackground = true, Name = $"Exit: {name}" };
        thread.Start();
        if (thread.Join(limit)) return true;
        Log.Warning("[Exit] {Step} not done after {Ms} ms, going on without it", name, (int)limit.TotalMilliseconds);
        return false;
    }

    /// <summary>Whatever still hangs by then, the process ends.</summary>
    public static void Within(TimeSpan limit) => new Thread(() =>
    {
        Thread.Sleep(limit);
        // The log may be what hangs.
        var said = new Thread(() => { Log.Error("[Exit] Still here after {Seconds} s, ending the process", limit.TotalSeconds); Log.CloseAndFlush(); }) { IsBackground = true };
        said.Start();
        said.Join(500);
        Now();
    }) { IsBackground = true, Name = "Exit: limit" }.Start();

    /// <summary>
    /// Ends the process without ExitProcess, which first lets every loaded DLL (SimConnect, audio and joystick drivers)
    /// clean up, and waits for them without a limit.
    /// </summary>
    public static void Now()
    {
        if (OperatingSystem.IsWindows()) TerminateProcess(GetCurrentProcess(), (uint)Environment.ExitCode);
        Environment.Exit(Environment.ExitCode);
    }

    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")] private static extern bool TerminateProcess(IntPtr process, uint code);
}

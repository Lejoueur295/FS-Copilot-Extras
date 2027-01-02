namespace FsCopilot.Tests;

using System.Runtime.CompilerServices;

// Many tests wait on a thread while others run. The pool adds new ones slowly, and a pretend network or GSX in another
// test then stood still for seconds: it failed now and then in a full run, never alone.
internal static class EnoughThreads
{
    [ModuleInitializer]
    internal static void Set() => ThreadPool.SetMinThreads(200, 200);
}

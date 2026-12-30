// One helper program for every aircraft. FS Copilot starts it in the mode the aircraft needs: * a350:  typing and
// dual input of every aircraft with a file in Extras\ (..\A350Keys, first made for the A350) * fenix: MCDU, EFB
// and options of the Fenix A319/A320/A321 (..\FenixSync) * check: says what the files in Extras\ switch on, and
// what is wrong in them. Nothing is started. Each mode is a process of its own with its own settings and log, so
// one can never stop the other.
namespace FsCopilotExtras;

static class Launcher
{
    static int Main(string[] args)
    {
        var rest = args.Skip(1).ToArray();
        switch (args.FirstOrDefault())
        {
            case "a350": A350Keys.App.Main(rest); return 0;
            case "check": return Check(rest);
            case "fenix": return FenixSync.App.Main(rest);
        }
        Console.WriteLine("This is a part of FS Copilot, which starts it by itself. Open FsCopilot.exe instead.");
        if (!Console.IsInputRedirected) { Console.WriteLine("Press a key to close."); Console.ReadKey(true); }
        return 2;
    }

    static int Check(string[] args)
    {
        IReadOnlyList<FsCopilot.Simulation.ExtraAircraft> all = args.Length > 0 && File.Exists(args[0])
            ? [FsCopilot.Simulation.ExtraAircraft.Parse(File.ReadAllText(args[0]), Path.GetFileName(args[0]))]
            : FsCopilot.Simulation.ExtraAircraft.All;
        if (all.Count == 0) Console.WriteLine("No files in " + FsCopilot.Simulation.ExtraAircraft.Folder);
        foreach (var a in all)
        {
            Console.WriteLine(a.Source);
            foreach (var line in a.Describe()) Console.WriteLine("  " + line);
            foreach (var p in a.Problems) Console.WriteLine("  TO FIX  " + p);
        }
        return all.Any(a => a.Problems.Count > 0) ? 1 : 0;
    }
}

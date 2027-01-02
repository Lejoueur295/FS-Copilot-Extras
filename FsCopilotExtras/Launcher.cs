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
            case "draft": return Draft(rest, false, false);
            case "learn": return Draft([.. rest.Where(a => a != "--try")], true, rest.Contains("--try"));
            case "fenix": return FenixSync.App.Main(rest);
        }
        Console.WriteLine("This is a part of FS Copilot, which starts it by itself. Open FsCopilot.exe instead.");
        if (!Console.IsInputRedirected) { Console.WriteLine("Press a key to close."); Console.ReadKey(true); }
        return 2;
    }

    // draft "aircraft folder" ["folder it shares parts with" ...]: a first profile from the cockpit's files. It goes to Drafts, never
    // to Definitions: FS Copilot would use it, and nobody has tried it yet.
    // learn: the same with the aircraft loaded in the simulator (Learn.cs).
    static int Draft(string[] folders, bool inSim, bool tryIt)
    {
        if (folders.Length == 0 || folders.FirstOrDefault(f => !Directory.Exists(f)) is { } none && none.Length > 0)
        {
            Console.WriteLine(folders.Length == 0 ? $"Give the aircraft's folder (in Community): FsCopilotExtras.exe {(inSim ? "learn" : "draft")} \"C:\\...\\Community\\my-aircraft\"" : "Not a folder: " + folders.First(f => !Directory.Exists(f)));
            return 2;
        }
        var blocks = Learn.SimulatorFolder();
        if (blocks is null) Console.WriteLine("The simulator's own building blocks weren't found: switches made with them can be missing.");
        if ((inSim ? Learn.Run(folders, tryIt) : FsCopilot.Simulation.ProfileDraft.Read(folders, blocks)) is not { } draft) return 1;
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(folders[0])));
        foreach (var f in draft.Unread) Console.WriteLine("Couldn't be read: " + f);
        if (draft.Missing.Count > 0) Console.WriteLine($"Not complete: {draft.Missing.Count} building blocks are in another package. Add its folder as well.");
        if (draft.Controls.Count == 0)
        {
            Console.WriteLine($"Nothing to make a profile from in {name}. Its cockpit files are encrypted, or its cockpit is in another package.");
            return 1;
        }
        var into = Path.Combine(AppContext.BaseDirectory, "Drafts");
        Directory.CreateDirectory(into);
        var file = Path.Combine(into, name + ".yaml");
        for (var n = 2; File.Exists(file); n++) file = Path.Combine(into, $"{name} {n}.yaml");      // somebody may have worked on the last one
        File.WriteAllText(file, draft.Yaml(name));
        Console.WriteLine($"{draft.Clickable} things can be clicked: {draft.Clickable - draft.Left.Count} are in the draft, {draft.Left.Count} are listed in it with the reason why not.");
        Console.WriteLine(file);
        return 0;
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

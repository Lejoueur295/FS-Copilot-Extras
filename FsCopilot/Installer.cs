using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace FsCopilot;

public class Installer
{
    private const string BridgeName = "fscopilot-bridge";
    
    private const string YcPackage = "YourControls";
    
    private static readonly string Source = Path.Combine(AppContext.BaseDirectory, "Community", BridgeName);

    private static readonly string ProfilesPath = Path.Combine(AppContext.BaseDirectory, "Definitions");

    // The bridge's files that are different in MSFS 2020: its module is built for that sim, the 2024 one doesn't
    // load there.
    private static readonly string Source2020 = Path.Combine(AppContext.BaseDirectory, "MSFS2020");

    internal sealed record Sim(string Name, bool Is2020, string Community);

    // 2024 first: with one Community folder for both sims, that one's bridge goes in it.
    private static readonly (string Name, bool Is2020, string UserCfg)[] Configs =
    [
        ("MSFS 2024 (Store)", false, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Packages", "Microsoft.Limitless_8wekyb3d8bbwe", "LocalCache", "UserCfg.opt")),
        ("MSFS 2024 (Steam)", false, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Microsoft Flight Simulator 2024", "UserCfg.opt")),
        ("MSFS 2020 (Store)", true, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Packages", "Microsoft.FlightSimulator_8wekyb3d8bbwe", "LocalCache", "UserCfg.opt")),
        ("MSFS 2020 (Steam)", true, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Microsoft Flight Simulator", "UserCfg.opt"))
    ];

    private static readonly Lazy<IReadOnlyList<Sim>> Found = new(() =>
    {
        var sims = Find(Configs);
        if (sims.Count == 0) Log.Warning("[Application] No simulator found: the bridge can't be installed");
        foreach (var sim in sims) Log.Information("[Application] {Sim}: {Community}", sim.Name, sim.Community);
        return sims;
    });
    private static IReadOnlyList<Sim> Sims => Found.Value;

    // The simulators on this PC. A sim that was removed leaves its UserCfg.opt behind, and its packages can be on a
    // drive that isn't there: those are left out, they must not keep the other sim from getting its bridge.
    internal static IReadOnlyList<Sim> Find(IEnumerable<(string Name, bool Is2020, string UserCfg)> configs)
    {
        var sims = new List<Sim>();
        foreach (var (name, is2020, userCfg) in configs)
        {
            try
            {
                if (!File.Exists(userCfg)) continue;
                var packages = ReadInstalledPackagesPath(userCfg);
                if (packages.Length == 0 || !Directory.Exists(packages))
                {
                    Log.Information("[Application] {Sim} skipped, its packages folder isn't there: {Path}", name, packages);
                    continue;
                }
                var community = Path.Combine(Path.TrimEndingDirectorySeparator(packages), "Community");
                if (!sims.Any(s => s.Community.Equals(community, StringComparison.OrdinalIgnoreCase)))
                    sims.Add(new(name, is2020, community));
            }
            catch (Exception e) { Log.Warning("[Application] {Sim} skipped. {Error}", name, e.Message); }
        }
        return sims;
    }

    /// Finds InstalledPackagesPath from UserCfg.opt (MS Store or Steam).
    private static string ReadInstalledPackagesPath(string userCfgPath)
    {
        foreach (var line in File.ReadAllLines(userCfgPath))
        {
            if (!line.TrimStart().StartsWith("InstalledPackagesPath", StringComparison.OrdinalIgnoreCase)) continue;
            var m = Regex.Match(line, "\"([^\"]+)\"");
            if (!m.Success) continue;
            return Path.GetFullPath(Environment.ExpandEnvironmentVariables(m.Groups[1].Value));
        }

        return string.Empty;
    }

    /// The bridge's files for one sim: by their place in the package, where to copy them from.
    internal static IReadOnlyDictionary<string, string> BridgeFiles(string source, string source2020, bool is2020)
    {
        var files = GetDirectoryFileMap(source);
        // No walkaround there, and other characters.
        if (is2020) foreach (var figure in files.Keys.Where(f => f.StartsWith(Simulation.AvatarSlots.Folder + "/", StringComparison.OrdinalIgnoreCase)).ToArray()) files.Remove(figure);
        if (is2020 && Directory.Exists(source2020))
            foreach (var (relativePath, path) in GetDirectoryFileMap(source2020)) files[relativePath] = path;
        return files;
    }

    public static IEnumerable<string> Report() => Sims.Count == 0 ? ["No simulator found"] : Sims.Select(sim =>
        $"{sim.Name}: {sim.Community}, bridge {(Directory.Exists(Source) && !Outdated(sim, Source, Source2020) ? "up to date" : "to be installed")}");

    public static bool RequiresInstallation =>
        RequiresBridgeInstallation || RequiresProfilesSetup || RequiresUninstallYC;

    public static bool RequiresBridgeInstallation =>
        Directory.Exists(Source) && Sims.Any(sim => Outdated(sim, Source, Source2020));

    internal static bool Outdated(Sim sim, string source, string source2020)
    {
        var target = Path.Combine(sim.Community, BridgeName);
        return !Directory.Exists(target) || FilesDiffer(BridgeFiles(source, source2020, sim.Is2020), GetDirectoryFileMap(target));
    }

    public static bool RequiresUninstallYC => Sims
        .Select(sim => Path.Combine(sim.Community, YcPackage))
        .Any(Directory.Exists);

    public static bool RequiresProfilesSetup =>
        !HasInstalledYamlProfiles();
    
    private static bool HasInstalledYamlProfiles()
    {
        if (!Directory.Exists(ProfilesPath))
            return false;

        return Directory.EnumerateFiles(ProfilesPath, "*", SearchOption.TopDirectoryOnly)
            .Any(path =>
            {
                var extension = Path.GetExtension(path);
                return extension.Equals(".yaml", StringComparison.OrdinalIgnoreCase) ||
                       extension.Equals(".yml", StringComparison.OrdinalIgnoreCase);
            });
    }

    /// <summary>The blank figures of every MSFS 2024 here.</summary>
    public static IReadOnlyList<string> FigureFolders => Sims.Where(s => !s.Is2020)
        .Select(s => Path.Combine(s.Community, BridgeName, Simulation.AvatarSlots.Folder)).Where(Directory.Exists).ToArray();

    public static void DeployBridge()
    {
        if (!Directory.Exists(Source))
        {
            Log.Debug("[Application] Missing FS Copilot module. Skipped");
            return;
        }
        Deploy(Sims, Source, Source2020);
    }

    // Every sim gets its bridge, also after another one failed. Then setup reports what failed: a half-copied bridge
    // must not read as "Setup complete".
    internal static void Deploy(IEnumerable<Sim> sims, string source, string source2020)
    {
        var failed = new List<string>();
        foreach (var sim in sims)
        {
            try
            {
                if (!Outdated(sim, source, source2020)) continue;
                var target = Path.Combine(sim.Community, BridgeName);
                if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
                foreach (var (relativePath, path) in BridgeFiles(source, source2020, sim.Is2020))
                {
                    var file = Path.Combine(target, relativePath);
                    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                    File.Copy(path, file, overwrite: true);
                }
                Log.Information("[Application] Bridge installed for {Sim}", sim.Name);
            }
            catch (Exception e)
            {
                Log.Error(e, "[Application] Bridge not installed for {Sim}", sim.Name);
                failed.Add($"{sim.Name}: {e.Message}");
            }
        }
        if (failed.Count > 0) throw new IOException(string.Join(Environment.NewLine, failed));
    }

    private static bool FilesDiffer(IReadOnlyDictionary<string, string> sourceFiles, IReadOnlyDictionary<string, string> targetFiles)
    {
        if (sourceFiles.Count != targetFiles.Count)
            return true;

        foreach (var (relativePath, sourceFilePath) in sourceFiles)
        {
            if (!targetFiles.TryGetValue(relativePath, out var targetFilePath))
                return true;

            if (new FileInfo(sourceFilePath).Length != new FileInfo(targetFilePath).Length)
                return true;

            // The blank figures get filled in with the crew's looks.
            if (!Simulation.AvatarSlots.IsSlotFile(relativePath) && !FilesHaveSameContent(sourceFilePath, targetFilePath))
                return true;
        }

        return false;
    }

    private static Dictionary<string, string> GetDirectoryFileMap(string rootDir)
    {
        return Directory
            .GetFiles(rootDir, "*", SearchOption.AllDirectories)
            .ToDictionary(
                path => Path.GetRelativePath(rootDir, path).Replace('\\', '/'),
                path => path,
                StringComparer.OrdinalIgnoreCase);
    }

    private static bool FilesHaveSameContent(string file1, string file2)
    {
        using var sha256 = SHA256.Create();

        using var stream1 = File.OpenRead(file1);
        using var stream2 = File.OpenRead(file2);

        var hash1 = sha256.ComputeHash(stream1);
        var hash2 = sha256.ComputeHash(stream2);

        return hash1.AsSpan().SequenceEqual(hash2);
    }
    
    public static void DeployProfiles(IEnumerable<ProfileFile> profiles)
    {
        try
        {
            Directory.CreateDirectory(ProfilesPath);

            foreach (var profile in profiles)
            {
                var safeRelativePath = profile.RelativePath.Replace('\\', '/').TrimStart('/');

                if (string.IsNullOrWhiteSpace(safeRelativePath))
                    continue;

                var fullPath = Path.GetFullPath(Path.Combine(ProfilesPath, safeRelativePath));
                // With the separator, so "Definitions-old" is not taken for inside "Definitions".
                var profilesRootFullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(ProfilesPath)) + Path.DirectorySeparatorChar;

                if (!fullPath.StartsWith(profilesRootFullPath, StringComparison.OrdinalIgnoreCase))
                    continue;

                var directory = Path.GetDirectoryName(fullPath);
                if (!string.IsNullOrEmpty(directory))
                    Directory.CreateDirectory(directory);

                File.WriteAllBytes(fullPath, profile.Content);
            }
        }
        catch (Exception e)
        {
            Log.Warning("[Application] Failed to deploy profiles. {Error}", e.Message);
        }
    }

    public static void DeleteYC()
    {
        foreach (var sim in Sims)
        {
            var target = Path.Combine(sim.Community, YcPackage);
            // To the Recycle Bin, so a pilot who still wants YourControls can restore it.
            if (Directory.Exists(target))
                Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(target,
                    Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                    Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
        }
    }
}
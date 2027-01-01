namespace FsCopilot;

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FsCopilot.Simulation;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;

/// <summary>
/// Profiles come from our GitHub page. A profile, the modules it includes, its Extras file and the screens list belong
/// together, so they are checked and downloaded together.
/// </summary>
public sealed class GitHubProfiles(HttpClient http, string folder, string version)
{
    // The GitHub page our releases and profiles come from.
    internal const string Repository = "Lejoueur295/FS-Copilot-Extras";
    private const string Raw = $"https://raw.githubusercontent.com/{Repository}/main/";
    private const string Tree = $"https://api.github.com/repos/{Repository}/git/trees/main?recursive=1";
    // Which version of each file came from GitHub (or with the app), so a file somebody changed isn't offered all the time.
    internal const string SeenFile = "Definitions/from-github.txt";

    private const string Definitions = "Definitions/";

    private static bool Fits(string page, string app) =>
        page == app || System.Version.TryParse(page, out var theirs) && System.Version.TryParse(app, out var ours) && theirs <= ours;

    /// <summary>
    /// The files that are newer on GitHub, empty when there are none or it can't be reached. Null when the page has
    /// nothing for this aircraft, or only for a newer version of the app.
    /// </summary>
    public async Task<IReadOnlyList<ProfileFile>?> Check(string profile, string? extras, CancellationToken ct)
    {
        try
        {
            // Files for a newer app may use things this one doesn't know. Files for an older one are fine: a pre-release
            // is ahead of the page.
            var project = await Get("FsCopilot/FsCopilot.csproj", ct);
            if (project is null || !Fits(Regex.Match(Text(project), "<Version>(.+?)</Version>").Groups[1].Value, version)) return null;

            var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            var main = $"Definitions/{profile}.yaml";
            if (await Get(main, ct) is not { } yaml) return null;
            files[main] = yaml;
            if (extras is not null)
            {
                if (await Get($"Extras/{extras}", ct) is not { } extra) return [];
                files[$"Extras/{extras}"] = extra;
            }
            if (await Get("Definitions/screens.yaml", ct) is { } screens) files["Definitions/screens.yaml"] = screens;

            var open = new Queue<string>(Includes(yaml));
            while (open.TryDequeue(out var name))
            {
                var path = $"Definitions/{name}";
                // some profiles name a module that doesn't exist, those stay without it
                if (files.ContainsKey(path) || await Get(path, ct) is not { } module) continue;
                files[path] = module;
                foreach (var next in Includes(module)) open.Enqueue(next);
            }

            var seen = ReadSeen();
            var known = seen.Count;
            var changed = false;
            var newer = new List<ProfileFile>();
            foreach (var (path, content) in files)
            {
                var theirs = Hash(content);
                var ours = File.Exists(Local(path)) ? Hash(await File.ReadAllBytesAsync(Local(path), ct)) : null;
                if (ours is not null && (ours == theirs || !seen.ContainsKey(path)) && seen.GetValueOrDefault(path) != ours)
                {
                    seen[path] = ours;
                    changed = true;
                }
                if (ours != theirs && (ours is null || seen.GetValueOrDefault(path) != theirs)) newer.Add(new(path, content));
            }
            if (changed || seen.Count != known) WriteSeen(seen);
            return newer;
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            Log.Warning("[Application] Profiles on GitHub unavailable. {Error}", e.Message);
            return [];
        }
    }

    /// <summary>
    /// Every profile on the page, for an app that has none. The paths are inside Definitions. Tries until it works or
    /// it's cancelled.
    /// </summary>
    public async Task<IReadOnlyList<ProfileFile>> All(CancellationToken ct)
    {
        for (var delay = TimeSpan.FromSeconds(2); ; delay = TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 2, 10)))
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, Tree);
                request.Headers.UserAgent.ParseAdd("FS-Copilot-Updater");   // GitHub wants one
                using var response = await http.SendAsync(request, ct);
                response.EnsureSuccessStatusCode();
                using var tree = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
                var paths = tree.RootElement.GetProperty("tree").EnumerateArray()
                    .Select(f => f.GetProperty("path").GetString()!)
                    .Where(p => p.StartsWith(Definitions, StringComparison.Ordinal) && Usable(p)).ToArray();

                var files = new ConcurrentBag<ProfileFile>();
                await Parallel.ForEachAsync(paths, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct },
                    async (path, stop) =>
                    {
                        if (await Get(path, stop) is { } content) files.Add(new(path[Definitions.Length..], content));
                    });
                return [.. files.OrderBy(f => f.RelativePath, StringComparer.Ordinal)];
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                Log.Warning("[Application] Profiles download failed. Retrying in {Delay}s. {Error}", delay.TotalSeconds, e.Message);
                await Task.Delay(delay, ct);
            }
        }
    }

    /// <summary>All the files or none: a file that can't be read stops it.</summary>
    public bool Save(IReadOnlyList<ProfileFile> files)
    {
        try
        {
            foreach (var file in files)
            {
                if (file.RelativePath.StartsWith("Extras/", StringComparison.OrdinalIgnoreCase))
                {
                    var problems = ExtraAircraft.Parse(Text(file.Content), Path.GetFileName(file.RelativePath)).Problems;
                    if (problems.Count > 0) throw new InvalidDataException($"{file.RelativePath}: {problems[0]}");
                }
                else Includes(file.Content);
            }

            var seen = ReadSeen();
            foreach (var file in files)
            {
                var path = Local(file.RelativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllBytes(path + ".new", file.Content);
                // changed by the pilot: theirs stays next to it
                if (File.Exists(path) && Hash(File.ReadAllBytes(path)) != seen.GetValueOrDefault(file.RelativePath))
                    File.Copy(path, path + ".mine", true);
            }
            // The Extras file goes last, the helper reads it again as soon as it changes.
            foreach (var file in files.OrderBy(f => f.RelativePath.StartsWith("Extras/", StringComparison.OrdinalIgnoreCase)))
            {
                File.Move(Local(file.RelativePath) + ".new", Local(file.RelativePath), true);
                seen[file.RelativePath] = Hash(file.Content);
                Log.Information("[Application] {File} updated from GitHub", file.RelativePath);
            }
            WriteSeen(seen);
            return true;
        }
        catch (Exception e)
        {
            Log.Error(e, "[Application] The profile from GitHub wasn't saved");
            return false;
        }
    }

    /// <summary>
    /// Remembers the files as they came with the app, before the pilot changes one: that's how we know later whose it is.
    /// </summary>
    public void Remember()
    {
        try
        {
            var seen = ReadSeen();
            var known = seen.Count;
            foreach (var path in new[] { "Definitions", "Extras" }.Select(Local).Where(Directory.Exists)
                         .SelectMany(d => Directory.GetFiles(d, "*.yaml", SearchOption.AllDirectories)))
                seen.TryAdd(Path.GetRelativePath(folder, path).Replace('\\', '/'), Hash(File.ReadAllBytes(path)));
            if (seen.Count != known) WriteSeen(seen);
        }
        catch (Exception e) { Log.Warning("[Application] {File} not written. {Error}", SeenFile, e.Message); }
    }

    internal bool ChangedByPilot(string path) =>
        ReadSeen().TryGetValue(path.Replace('\\', '/'), out var came) && Hash(File.ReadAllBytes(Local(path.Replace('\\', '/')))) != came;

    /// <summary>After an update of the app: its files are the ones to compare with now.</summary>
    internal void Installed(IEnumerable<string> files)
    {
        var seen = ReadSeen();
        foreach (var path in files.Select(f => f.Replace('\\', '/')).Where(f => f.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase)
                     && (f.StartsWith("Definitions/", StringComparison.OrdinalIgnoreCase) || f.StartsWith("Extras/", StringComparison.OrdinalIgnoreCase))))
            seen[path] = Hash(File.ReadAllBytes(Local(path)));
        WriteSeen(seen);
    }

    private async Task<byte[]?> Get(string path, CancellationToken ct)
    {
        using var response = await http.GetAsync(Raw + string.Join('/', path.Split('/').Select(Uri.EscapeDataString)), ct);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsByteArrayAsync(ct);
    }

    // Piece by piece: some profiles have the same word twice in a line. The app takes the last one, YamlStream gives up.
    private static List<string> Includes(byte[] yaml)
    {
        var names = new List<string>();
        var parser = new Parser(new StringReader(Text(yaml)));
        parser.Consume<StreamStart>();
        if (!parser.TryConsume<DocumentStart>(out _) || !parser.TryConsume<MappingStart>(out _)) return names;
        while (!parser.TryConsume<MappingEnd>(out _))
        {
            var include = parser.Current is Scalar { Value: "include" };
            parser.SkipThisAndNestedEvents();
            if (!include || !parser.TryConsume<SequenceStart>(out _)) { parser.SkipThisAndNestedEvents(); continue; }
            while (!parser.TryConsume<SequenceEnd>(out _))
            {
                if (parser.Current is Scalar { Value: var name } && Usable(name.Trim())) names.Add(name.Trim());
                parser.SkipThisAndNestedEvents();
            }
        }
        return names;
    }

    private static bool Usable(string name) =>
        name.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase) && !name.Contains("..") && !name.Contains(':') && !name.Contains('\\') && name[0] != '/';

    private string Local(string path) => Path.Combine([folder, .. path.Split('/')]);

    private static string Text(byte[] content) => Encoding.UTF8.GetString(content).TrimStart('\uFEFF');

    // Without line ends: GitHub and Windows don't use the same ones.
    private static string Hash(byte[] content) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Text(content).Replace("\r\n", "\n"))))[..16];

    private Dictionary<string, string> ReadSeen()
    {
        var seen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(Local(SeenFile))) return seen;
        foreach (var line in File.ReadAllLines(Local(SeenFile)))
            if (line.Length > 17 && line[16] == ' ') seen[line[17..]] = line[..16];
        return seen;
    }

    private void WriteSeen(Dictionary<string, string> seen) =>
        File.WriteAllLines(Local(SeenFile), seen.OrderBy(s => s.Key, StringComparer.OrdinalIgnoreCase).Select(s => $"{s.Value} {s.Key}"));
}

public sealed record ProfileFile(string RelativePath, byte[] Content);

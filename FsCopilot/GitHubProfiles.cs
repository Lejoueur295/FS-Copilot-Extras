namespace FsCopilot;

using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using FsCopilot.Simulation;
using YamlDotNet.RepresentationModel;

/// <summary>
/// The profiles of aircraft with an Extras file come from our GitHub page. A profile, the modules it includes, its Extras
/// file and the screens list belong together, so they are checked and downloaded together.
/// </summary>
public sealed class GitHubProfiles(HttpClient http, string folder, string version)
{
    private const string Raw = $"https://raw.githubusercontent.com/{Updater.Repository}/main/";
    // Which version of each file came from GitHub (or with the app), so a file somebody changed isn't offered all the time.
    private const string SeenFile = "Definitions/from-github.txt";

    /// <summary>The files that are newer on GitHub, empty when there are none or it can't be reached.</summary>
    public async Task<IReadOnlyList<ProfileFile>> Check(string profile, string? extras, CancellationToken ct)
    {
        try
        {
            // Files for a newer app may use things this one doesn't know. The app has its own update notice.
            var project = await Get("FsCopilot/FsCopilot.csproj", ct);
            if (project is null || Regex.Match(Text(project), "<Version>(.+?)</Version>").Groups[1].Value != version) return [];

            var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            var main = $"Definitions/{profile}.yaml";
            if (await Get(main, ct) is not { } yaml) return [];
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
                else Read(file.Content);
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

    private async Task<byte[]?> Get(string path, CancellationToken ct)
    {
        using var response = await http.GetAsync(Raw + string.Join('/', path.Split('/').Select(Uri.EscapeDataString)), ct);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsByteArrayAsync(ct);
    }

    private static YamlMappingNode? Read(byte[] yaml)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(Text(yaml)));
        return stream.Documents.Count > 0 ? stream.Documents[0].RootNode as YamlMappingNode : null;
    }

    private static IEnumerable<string> Includes(byte[] yaml) =>
        Read(yaml)?.Children.FirstOrDefault(c => c.Key is YamlScalarNode { Value: "include" }).Value is YamlSequenceNode list
            ? list.OfType<YamlScalarNode>().Select(n => n.Value?.Trim() ?? "")
                .Where(n => n.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase) && !n.Contains("..") && !n.Contains(':') && !n.Contains('\\') && n[0] != '/')
            : [];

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

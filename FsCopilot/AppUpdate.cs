namespace FsCopilot;

using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

/// <summary>A newer version on GitHub. Zip is null when there's nothing we can install, only the page.</summary>
public sealed record AppRelease(string Version, string Page, string? Zip = null, string? Sha256 = null, long Size = 0, string? Signature = null);

/// <summary>
/// New versions of the app come from our GitHub releases. Windows doesn't let a running program be replaced, so the new
/// version, unpacked next to this one, copies itself over it once this one has closed (Finish).
/// </summary>
public sealed class AppUpdate(HttpClient http, string folder, string version, string signingKey = AppUpdate.SigningKey)
{
    /// <summary>
    /// The public half of the key our releases are signed with, made by .github/sign-release.sh. With a key here, only a
    /// release signed with the other half is installed, so GitHub alone can't bring in a program. Empty: no signature is
    /// asked for.
    /// </summary>
    public const string SigningKey = "";

    public const string FinishArg = "--finish-update";
    private const string Exe = "FsCopilot.exe";
    private const string Backup = "Before the update";
    private const string Releases = $"https://api.github.com/repos/{Updater.Repository}/releases";
    private const string Downloads = $"https://github.com/{Updater.Repository}/releases/download/";

    private string Staging => Path.Combine(folder, "Update");
    private string ResultFile => Path.Combine(Staging, "result.txt");

    /// <summary>The folder of the unpacked new version, once it's ready.</summary>
    public string? Ready { get; private set; }
    /// <summary>Start the app again after the update.</summary>
    public bool StartAgain { get; set; }

    /// <summary>
    /// When the app goes: now, or not yet? A restart for the connection settings in the middle of a flight isn't the moment, the
    /// new version would want the simulator closed first. It's offered again after the restart.
    /// </summary>
    public bool InstallNow(bool restarting, bool simRunning) => Ready is not null && (StartAgain || !restarting || !simRunning);

    public static bool SimRunning =>
        new[] { "FlightSimulator2024", "FlightSimulator" }.Any(name => Process.GetProcessesByName(name).Length > 0);

    /// <summary>Not when started from inside a zip: that folder is gone afterwards. And not in a read-only one.</summary>
    public bool CanInstall
    {
        get
        {
            if (Path.GetFullPath(folder).StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase)) return false;
            try
            {
                var probe = Path.Combine(folder, "update-test.tmp");
                File.WriteAllText(probe, "");
                File.Delete(probe);
                return true;
            }
            catch { return false; }
        }
    }

    /// <summary>The newest release above this version. Pre-releases only for who already uses one.</summary>
    public async Task<AppRelease?> Check(CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, Releases + "?per_page=30");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            request.Headers.UserAgent.ParseAdd("FS-Copilot-Updater");
            using var response = await http.SendAsync(request, ct);
            response.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));

            var all = doc.RootElement.EnumerateArray()
                .Where(r => !r.GetProperty("draft").GetBoolean())
                .Select(r => (Json: r, Number: Number(r.GetProperty("tag_name").GetString()), Pre: r.GetProperty("prerelease").GetBoolean()))
                .Where(r => r.Number is not null).ToList();
            if (Number(version) is not { } ours) return null;
            var pre = all.Any(r => r.Pre && r.Number == ours);
            var newest = all.Where(r => r.Number > ours && (pre || !r.Pre)).OrderByDescending(r => r.Number).FirstOrDefault();
            if (newest.Number is null) return null;

            var found = new AppRelease(newest.Number.ToString(), newest.Json.GetProperty("html_url").GetString()!);
            var assets = newest.Json.GetProperty("assets").EnumerateArray().ToList();
            foreach (var asset in assets)
            {
                // the app itself, not a test bridge or something else next to it
                var name = asset.GetProperty("name").GetString() ?? "";
                if (!Regex.IsMatch(name, @"^FS-Copilot-\d+(\.\d+)+\.zip$")) continue;
                var url = asset.GetProperty("browser_download_url").GetString() ?? "";
                var digest = asset.TryGetProperty("digest", out var d) ? d.GetString() ?? "" : "";
                if (!url.StartsWith(Downloads, StringComparison.OrdinalIgnoreCase) || !digest.StartsWith("sha256:")) continue;
                var signature = assets.Where(a => a.GetProperty("name").GetString() == name + ".sig")
                    .Select(a => a.GetProperty("browser_download_url").GetString()).FirstOrDefault();
                if (signingKey.Length > 0 && signature?.StartsWith(Downloads, StringComparison.OrdinalIgnoreCase) != true)
                {
                    Log.Warning("[Update] {File} isn't signed, so it isn't installed from here", name);
                    continue;
                }
                return found with { Zip = url, Sha256 = digest["sha256:".Length..], Size = asset.GetProperty("size").GetInt64(), Signature = signature };
            }
            return found;
        }
        catch (Exception e)
        {
            if (!ct.IsCancellationRequested) Log.Warning("[Update] GitHub unavailable. {Error}", e.Message);
            return null;
        }
    }

    /// <summary>Downloads and unpacks it. Nothing of the running version is touched yet.</summary>
    public async Task<bool> Download(AppRelease release, Action<int> percent, CancellationToken ct)
    {
        try
        {
            Ready = null;
            if (release.Zip is null) return false;
            if (Directory.Exists(Staging)) Directory.Delete(Staging, true);
            Directory.CreateDirectory(Staging);
            var zip = Path.Combine(Staging, "update.zip");

            using (var response = await http.GetAsync(release.Zip, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                response.EnsureSuccessStatusCode();
                await using var from = await response.Content.ReadAsStreamAsync(ct);
                await using var to = File.Create(zip);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[128 * 1024];
                long done = 0;
                for (int n, last = -1; (n = await from.ReadAsync(buffer, ct)) > 0;)
                {
                    if ((done += n) > release.Size) throw new InvalidDataException("The download is too long");
                    hash.AppendData(buffer, 0, n);
                    await to.WriteAsync(buffer.AsMemory(0, n), ct);
                    var now = (int)(done * 100 / release.Size);
                    if (now != last) percent(last = now);
                }
                if (!Convert.ToHexString(hash.GetHashAndReset()).Equals(release.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("The download isn't the file GitHub has");
            }
            if (signingKey.Length > 0)
            {
                using var response = await http.GetAsync(release.Signature, ct);
                response.EnsureSuccessStatusCode();
                if (!Signed(signingKey, release.Version, release.Sha256!, await response.Content.ReadAsStringAsync(ct)))
                    throw new InvalidDataException("The download isn't signed by us");
            }

            // ExtractToDirectory refuses names that lead out of the folder
            var unpacked = Path.Combine(Staging, "new");
            await Task.Run(() => ZipFile.ExtractToDirectory(zip, unpacked), ct);
            File.Delete(zip);
            var root = Directory.GetFiles(unpacked, Exe, SearchOption.AllDirectories).Select(f => Path.GetDirectoryName(f)!).SingleOrDefault();
            if (root is null || !Directory.Exists(Path.Combine(root, "Definitions"))) throw new InvalidDataException("There's no FS Copilot in it");
            ct.ThrowIfCancellationRequested();
            Ready = root;
            Log.Information("[Update] {Version} is ready", release.Version);
            return true;
        }
        catch (Exception e)
        {
            if (!ct.IsCancellationRequested) Log.Error(e, "[Update] {Version} wasn't downloaded", release.Version);
            try { if (Directory.Exists(Staging)) Directory.Delete(Staging, true); } catch { }
            return false;
        }
    }

    /// <summary>The version is signed too: an old release can't be passed off as a new one.</summary>
    internal static bool Signed(string key, string version, string sha256, string signature)
    {
        try
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(key), out _);
            return ecdsa.VerifyData(Encoding.UTF8.GetBytes($"FS Copilot {version} {sha256.ToLowerInvariant()}"),
                Convert.FromBase64String(signature.Trim()), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        }
        catch (Exception e) when (e is FormatException or CryptographicException) { return false; }
    }

    /// <summary>Last thing before the app goes: the new version waits for it to close and does the rest.</summary>
    public void Launch(IEnumerable<string> args)
    {
        if (Ready is null) return;
        var start = new ProcessStartInfo(Path.Combine(Ready, Exe)) { WorkingDirectory = Ready, UseShellExecute = false };
        foreach (var a in (string[])[FinishArg, Path.TrimEndingDirectorySeparator(folder), $"{Environment.ProcessId}", StartAgain ? "start" : "stay", .. args])
            start.ArgumentList.Add(a);
        Process.Start(start);
    }

    /// <summary>At the next start: how it went goes to the log, and the unpacked copy goes away.</summary>
    public async Task CleanUp()
    {
        if (!Directory.Exists(Staging)) return;
        try { if (File.Exists(ResultFile)) Log.Information("[Update] {Result}", File.ReadAllText(ResultFile)); } catch { }
        // the program that did the update may still be closing
        for (var i = 0; i < 10; i++)
        {
            try { Directory.Delete(Staging, true); return; }
            catch { await Task.Delay(1000); }
        }
    }

    /// <summary>Runs in the new version, from its unpacked folder. False when the arguments aren't for it.</summary>
    public static bool RunHelper(string[] args)
    {
        if (args.Length < 4 || args[0] != FinishArg || !int.TryParse(args[2], out var pid)) return false;
        var folder = args[1];
        var result = Finish(AppContext.BaseDirectory, folder, pid, TimeSpan.FromSeconds(60));
        try { File.WriteAllText(Path.Combine(folder, "Update", "result.txt"), result); } catch { }
        if (args[3] != "start") return true;
        var start = new ProcessStartInfo(Path.Combine(folder, Exe)) { WorkingDirectory = folder, UseShellExecute = false };
        foreach (var a in args[4..]) start.ArgumentList.Add(a);
        Process.Start(start);
        return true;
    }

    /// <summary>
    /// Copies the new version over the old one. All or nothing: when a file can't be replaced, the old ones come back.
    /// Settings and everything else that isn't in the new version stays as it is.
    /// </summary>
    internal static string Finish(string source, string folder, int pid, TimeSpan patience)
    {
        var until = DateTime.UtcNow + patience;
        try { using var app = Process.GetProcessById(pid); app.WaitForExit(patience); }
        catch (ArgumentException) { } // already gone
        // The helper stays a moment longer, it puts the pilot's own settings back.
        while (!Free(Path.Combine(folder, Exe)) || !Free(Path.Combine(folder, "FsCopilotExtras.exe")))
        {
            if (DateTime.UtcNow > until) return "Not installed: FS Copilot was still running";
            Thread.Sleep(250);
        }

        var backup = Path.Combine(folder, Backup);
        var replaced = new List<(string Path, bool Existed)>();
        try
        {
            if (Directory.Exists(backup)) Directory.Delete(backup, true);
            var profiles = new GitHubProfiles(new HttpClient(), folder, "");
            // The programs last: if the PC goes off halfway, the old one still starts and offers it again.
            var files = Directory.GetFiles(source, "*", SearchOption.AllDirectories)
                .Select(f => Path.GetRelativePath(source, f))
                // This folder has a list of its own, the one in the zip doesn't know what the pilot had. Installed brings it up to date.
                .Where(f => !f.Replace('\\', '/').Equals(GitHubProfiles.SeenFile, StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => f.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)).ToList();
            foreach (var file in files)
            {
                string from = Path.Combine(source, file), to = Path.Combine(folder, file), old = Path.Combine(backup, file);
                var existed = File.Exists(to);
                if (existed && Same(from, to)) continue;
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                if (existed)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(old)!);
                    File.Copy(to, old, true);
                    if (profiles.ChangedByPilot(file)) File.Copy(to, to + ".mine", true);
                }
                File.Copy(from, to + ".new", true);
                replaced.Add((file, existed));
                File.Move(to + ".new", to, true);
            }
            profiles.Installed(files);
            return $"Installed, {replaced.Count} files replaced. The old ones are in \"{Backup}\"";
        }
        catch (Exception e)
        {
            foreach (var (file, existed) in replaced)
            {
                var to = Path.Combine(folder, file);
                try
                {
                    File.Delete(to + ".new");
                    if (existed) File.Copy(Path.Combine(backup, file), to, true);
                    else File.Delete(to);
                }
                catch { }
            }
            return $"Not installed, the old version is back: {e.Message}";
        }
    }

    private static bool Free(string path)
    {
        if (!File.Exists(path)) return true;
        try { using var f = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None); return true; }
        catch { return false; }
    }

    private static bool Same(string a, string b) =>
        new FileInfo(a).Length == new FileInfo(b).Length && File.ReadAllBytes(a).AsSpan().SequenceEqual(File.ReadAllBytes(b));

    // v1.2.3, 1.2.3 or 1.2.3-beta
    private static Version? Number(string? text) =>
        System.Version.TryParse((text ?? "").Trim().TrimStart('v', 'V').Split('-')[0], out var number) ? number : null;
}

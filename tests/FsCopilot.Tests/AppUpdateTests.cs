namespace FsCopilot.Tests;

using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Xunit;

// A new version from our GitHub releases, put in place of the old one.
public sealed class AppUpdateTests : IDisposable
{
    private const string Repo = "Lejoueur295/FS-Copilot-Extras";
    private readonly string _root = Directory.CreateTempSubdirectory("fsc-update").FullName;
    private readonly string _app;
    private string _releases = "[]";
    private byte[] _zip = [];
    private bool _offline;
    private string _signature = "";

    public AppUpdateTests()
    {
        _app = Path.Combine(_root, "app");
        Put(_app, "FsCopilot.exe", "old app");
        Put(_app, "FsCopilotExtras.exe", "old helper");
        Put(_app, "Definitions/A350.yaml", "old profile");
        Put(_app, "Definitions/same.yaml", "same");
        Put(_app, "Extras/A350.yaml", "old extras");
        Put(_app, "Extras/fenix.yaml", "old fenix");
        Put(_app, "settings.json", "mine");
    }

    public void Dispose() => Directory.Delete(_root, true);

    private sealed class Web(AppUpdateTests test) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (test._offline) throw new HttpRequestException("offline");
            var url = request.RequestUri!.AbsoluteUri;
            if (url.StartsWith($"https://api.github.com/repos/{Repo}/releases?"))
                return Task.FromResult(new HttpResponseMessage { Content = new StringContent(test._releases) });
            Assert.StartsWith($"https://github.com/{Repo}/releases/download/", url);
            if (url.EndsWith(".sig")) return Task.FromResult(new HttpResponseMessage { Content = new StringContent(test._signature) });
            return Task.FromResult(new HttpResponseMessage { Content = new ByteArrayContent(test._zip) });
        }
    }

    private AppUpdate New(string version = "1.5.2", string key = "") => new(new HttpClient(new Web(this)), _app, version, key);

    private static void Put(string folder, string path, string text)
    {
        var full = Path.Combine(folder, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
    }
    private string App(string path) => File.ReadAllText(Path.Combine(_app, path));

    private static string Release(string tag, bool pre, string assets = "", bool draft = false) =>
        $$"""{"tag_name":"{{tag}}","html_url":"https://github.com/{{Repo}}/releases/tag/{{tag}}","draft":{{(draft ? "true" : "false")}},"prerelease":{{(pre ? "true" : "false")}},"assets":[{{assets}}]}""";
    private static string Asset(string name, string sha = "00", long size = 1, string? host = null) =>
        $$"""{"name":"{{name}}","size":{{size}},"digest":"sha256:{{sha}}","browser_download_url":"{{host ?? $"https://github.com/{Repo}"}}/releases/download/x/{{name}}"}""";

    private static byte[] Zip(params (string Name, string Text)[] files)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create))
            foreach (var (name, text) in files)
                using (var s = zip.CreateEntry(name).Open()) s.Write(Encoding.UTF8.GetBytes(text));
        return ms.ToArray();
    }
    private static readonly (string, string)[] Next =
    [
        ("FS-Copilot-1.5.3/FsCopilot.exe", "new app"), ("FS-Copilot-1.5.3/FsCopilotExtras.exe", "new helper"),
        ("FS-Copilot-1.5.3/Definitions/A350.yaml", "new profile"), ("FS-Copilot-1.5.3/Definitions/same.yaml", "same"),
        ("FS-Copilot-1.5.3/Definitions/more.yaml", "more"), ("FS-Copilot-1.5.3/Extras/A350.yaml", "new extras"),
        // our zips have the list of their own files in them
        ("FS-Copilot-1.5.3/Definitions/from-github.txt", "0123456789ABCDEF Extras/fenix.yaml\r\n"), ("FS-Copilot-1.5.3/Extras/fenix.yaml", "new fenix")
    ];
    private AppRelease Offer(byte[] zip)
    {
        _zip = zip;
        return new("1.5.3", "page", $"https://github.com/{Repo}/releases/download/v1.5.3/FS-Copilot-1.5.3.zip", Convert.ToHexString(SHA256.HashData(zip)).ToLower(), zip.Length);
    }

    [Theory]
    [InlineData("1.5.2", "1.5.4")]   // on a pre-release: the next one is offered
    [InlineData("1.5.0", "1.5.1")]   // on a normal release: only normal ones
    [InlineData("1.4", "1.5.1")]
    [InlineData("1.5.4", null)]
    [InlineData("1.6", null)]
    [InlineData("unknown", null)]
    public async Task The_newest_one_that_fits_is_offered(string version, string? offered)
    {
        _releases = "[" + string.Join(",", Release("v1.9", true, draft: true), Release("test-30", true), Release("v1.5.2", true),
            Release("v1.5.4", true, Asset("FS-Copilot-1.5.4.zip")), Release("v1.5.0", false), Release("v1.5.1", false, Asset("FS-Copilot-1.5.1.zip"))) + "]";
        Assert.Equal(offered, (await New(version).Check(CancellationToken.None))?.Version);
    }

    [Fact]
    public async Task Only_our_own_app_zip_is_installed()
    {
        _releases = "[" + Release("v1.5.2", true) + "," + Release("v1.5.3", true, string.Join(",",
            Asset("FS-Copilot-1.5.3-bridge-for-MSFS2020-TEST.zip"), Asset("FS-Copilot-1.5.3.zip", host: "https://example.com"))) + "]";
        var found = await New().Check(CancellationToken.None);
        Assert.Equal("1.5.3", found!.Version);
        Assert.Null(found.Zip);   // only the page then
        _offline = true;
        Assert.Null(await New().Check(CancellationToken.None));
    }

    [Fact]
    public async Task The_new_version_takes_the_place_of_the_old_one()
    {
        new GitHubProfiles(new HttpClient(), _app, "1.5.2").Remember();
        Put(_app, "Extras/A350.yaml", "changed by the pilot");
        var update = New();
        var seen = new List<int>();
        Assert.True(await update.Download(Offer(Zip(Next)), seen.Add, CancellationToken.None));
        Assert.Equal(100, seen[^1]);
        Assert.Equal("old app", App("FsCopilot.exe"));   // not yet

        Assert.StartsWith("Installed, 6 files", AppUpdate.Finish(update.Ready!, _app, int.MaxValue, TimeSpan.FromSeconds(1)));
        Assert.Equal("new app", App("FsCopilot.exe"));
        Assert.Equal("new helper", App("FsCopilotExtras.exe"));
        Assert.Equal("new profile", App("Definitions/A350.yaml"));
        Assert.Equal("more", App("Definitions/more.yaml"));
        Assert.Equal("new extras", App("Extras/A350.yaml"));
        Assert.Equal("changed by the pilot", App("Extras/A350.yaml.mine"));
        Assert.False(File.Exists(Path.Combine(_app, "Definitions/A350.yaml.mine")));
        Assert.Equal("new fenix", App("Extras/fenix.yaml"));
        Assert.False(File.Exists(Path.Combine(_app, "Extras/fenix.yaml.mine")));   // nobody changed that one
        Assert.Equal("mine", App("settings.json"));
        Assert.Equal("old app", App("Before the update/FsCopilot.exe"));
        Assert.False(new GitHubProfiles(new HttpClient(), _app, "1.5.3").ChangedByPilot("Extras/A350.yaml"));
        Assert.Empty(Directory.GetFiles(_app, "*.new", SearchOption.AllDirectories));

        await New("1.5.3").CleanUp();
        Assert.False(Directory.Exists(Path.Combine(_app, "Update")));
    }

    [Fact]
    public async Task A_wrong_download_changes_nothing()
    {
        var update = New();
        var offer = Offer(Zip(Next));
        Assert.False(await update.Download(offer with { Sha256 = new('0', 64) }, _ => { }, CancellationToken.None));
        Assert.False(await update.Download(offer with { Size = 10 }, _ => { }, CancellationToken.None));
        Assert.False(await update.Download(Offer(Zip(("readme.txt", "no app"))), _ => { }, CancellationToken.None));
        Assert.False(await update.Download(Offer(Zip([.. Next, ("../../../evil.txt", "out")])), _ => { }, CancellationToken.None));
        Assert.Null(update.Ready);
        Assert.Empty(Directory.GetFiles(_root, "evil.txt", SearchOption.AllDirectories));
        Assert.Equal("old app", App("FsCopilot.exe"));
        Assert.False(Directory.Exists(Path.Combine(_app, "Update")));
    }

    private static string Public(ECDsa key) => Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
    private static string Sign(ECDsa key, string version, byte[] zip) => Convert.ToBase64String(key.SignData(
        Encoding.UTF8.GetBytes($"FS Copilot {version} {Convert.ToHexString(SHA256.HashData(zip)).ToLower()}"), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));

    [Fact]
    public async Task With_a_key_only_a_signed_release_is_installed()
    {
        using var ours = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var theirs = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var update = New(key: Public(ours));
        const string zip = "FS-Copilot-1.5.3.zip";

        _releases = "[" + Release("v1.5.3", false, Asset(zip)) + "]";
        var found = await update.Check(CancellationToken.None);
        Assert.Equal("1.5.3", found!.Version);
        Assert.Null(found.Zip);   // only the page then
        Assert.NotNull((await New().Check(CancellationToken.None))!.Zip);   // no key: as before

        _releases = "[" + Release("v1.5.3", false, Asset(zip) + "," + Asset(zip + ".sig")) + "]";
        found = await update.Check(CancellationToken.None);
        Assert.EndsWith(zip, found!.Zip);
        Assert.EndsWith(zip + ".sig", found.Signature);

        var offer = Offer(Zip(Next)) with { Signature = found.Signature };
        foreach (var bad in new[] { "", "not one", Sign(theirs, "1.5.3", _zip), Sign(ours, "1.5.2", _zip), Sign(ours, "1.5.3", [1]) })
        {
            _signature = bad;
            Assert.False(await update.Download(offer, _ => { }, CancellationToken.None));
            Assert.Null(update.Ready);
            Assert.False(Directory.Exists(Path.Combine(_app, "Update")));
        }
        _signature = Sign(ours, "1.5.3", _zip);
        Assert.True(await update.Download(offer, _ => { }, CancellationToken.None));
    }

    // Both lines and the file's digest come from .github/sign-release.sh. The key was made for this test.
    [Fact]
    public void What_the_script_signs_is_accepted()
    {
        const string key = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE6QBUmSGBO4WqvGqVyoVt/dFXJXvSQPXGKcimP7q637IEpLkmVMY3ujB7Qb9ht632hZVw/FPpeN0+bSoUbIlsug==";
        const string sha = "d5bd64a5c43b6f8cc7f6c7897e954e58b89abfed62e851a47f842de714cca7d0";
        const string signature = "MEYCIQCX1U1OkS9m9BQhxeT2MeWOyYTT1QQ77EZfeIygW/8wLwIhAIh0aaNy867qm99kbCnvkH9HyxY+FY1cVOR1E4cOx68o";
        Assert.True(AppUpdate.Signed(key, "1.5.4", sha, signature + "\n"));
        Assert.False(AppUpdate.Signed(key, "1.5.5", sha, signature));
    }

    // Empty until there is one. A broken one would end updates for everybody who has it.
    [Fact]
    public void The_apps_own_key_can_be_read()
    {
        if (AppUpdate.SigningKey == "") return;
        using var ecdsa = ECDsa.Create();
        ecdsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(AppUpdate.SigningKey), out _);
    }

    [Fact]
    public async Task A_restart_during_a_flight_doesnt_install()
    {
        var update = New();
        Assert.False(update.InstallNow(false, false));   // nothing downloaded
        Assert.True(await update.Download(Offer(Zip(Next)), _ => { }, CancellationToken.None));
        Assert.False(update.InstallNow(restarting: true, simRunning: true));
        Assert.True(update.InstallNow(restarting: true, simRunning: false));
        Assert.True(update.InstallNow(restarting: false, simRunning: true));   // closed by the pilot, as the button says
        update.StartAgain = true;
        Assert.True(update.InstallNow(false, false));
    }

    [Fact]
    public async Task If_a_file_cant_be_replaced_the_old_version_comes_back()
    {
        var update = New();
        Assert.True(await update.Download(Offer(Zip(Next)), _ => { }, CancellationToken.None));
        using (File.Open(Path.Combine(_app, "Extras/A350.yaml"), FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.StartsWith("Not installed, the old", AppUpdate.Finish(update.Ready!, _app, int.MaxValue, TimeSpan.FromSeconds(1)));
        Assert.Equal("old profile", App("Definitions/A350.yaml"));
        Assert.Equal("old extras", App("Extras/A350.yaml"));
        Assert.Equal("old app", App("FsCopilot.exe"));
        Assert.False(File.Exists(Path.Combine(_app, "Definitions/more.yaml")));
        Assert.Empty(Directory.GetFiles(_app, "*.new", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task It_waits_until_the_app_has_closed()
    {
        var update = New();
        Assert.True(await update.Download(Offer(Zip(Next)), _ => { }, CancellationToken.None));
        using (File.Open(Path.Combine(_app, "FsCopilot.exe"), FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.Contains("still running", AppUpdate.Finish(update.Ready!, _app, int.MaxValue, TimeSpan.FromSeconds(1)));
        Assert.Equal("old profile", App("Definitions/A350.yaml"));

        using var app = Process.Start(new ProcessStartInfo("ping", "-n 3 127.0.0.1") { CreateNoWindow = true, UseShellExecute = false })!;
        Assert.StartsWith("Installed", AppUpdate.Finish(update.Ready!, _app, app.Id, TimeSpan.FromSeconds(20)));
        Assert.True(app.HasExited);
    }

    // For real: FSC_UPDATE is a folder with an older version, it gets the newest one from our GitHub page.
    [Fact]
    public async Task From_the_real_page()
    {
        if (Environment.GetEnvironmentVariable("FSC_UPDATE") is not { } folder) return;
        var version = FileVersionInfo.GetVersionInfo(Path.Combine(folder, "FsCopilot.exe")).ProductVersion!.Split('+')[0];
        var update = new AppUpdate(new HttpClient { Timeout = TimeSpan.FromSeconds(30) }, folder, version);
        var release = await update.Check(CancellationToken.None);
        Assert.NotNull(release?.Zip);
        Assert.True(await update.Download(release, _ => { }, CancellationToken.None));
        var result = AppUpdate.Finish(update.Ready!, folder, int.MaxValue, TimeSpan.FromSeconds(2));
        Assert.StartsWith("Installed", result);
        File.WriteAllText(Path.Combine(folder, "Update", "result.txt"), $"{version} -> {release.Version}: {result}");
        Assert.StartsWith(release.Version, FileVersionInfo.GetVersionInfo(Path.Combine(folder, "FsCopilot.exe")).ProductVersion);
        Assert.Null(await new AppUpdate(new HttpClient(), folder, release.Version).Check(CancellationToken.None));
    }

    [Fact]
    public void Started_from_inside_a_zip_it_only_opens_the_page() => Assert.False(New().CanInstall);   // the test folder is in Temp too

    [Theory]
    [InlineData("--dev")]
    [InlineData("--finish-update", "folder")]
    [InlineData("--finish-update", "folder", "x", "start")]
    public void Other_arguments_are_not_for_it(params string[] args) => Assert.False(AppUpdate.RunHelper(args));
}

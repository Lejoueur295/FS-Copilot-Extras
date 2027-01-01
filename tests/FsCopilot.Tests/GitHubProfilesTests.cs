namespace FsCopilot.Tests;

using System.Net;
using System.Text;
using Xunit;

// Our profiles come from the GitHub page, with everything that belongs to them.
public sealed class GitHubProfilesTests : IDisposable
{
    private const string Profile = "Definitions/A350.yaml", Extras = "Extras/A350.yaml", Module = "Definitions/modules/fuel.yaml";
    private readonly string _folder = Directory.CreateTempSubdirectory("fsc-profiles").FullName;
    private readonly Dictionary<string, string> _page = new()
    {
        ["FsCopilot/FsCopilot.csproj"] = "<Project><Version>1.5.1</Version></Project>",
        [Profile] = "include:\n  - modules/fuel.yaml\n  - modules/gone.yaml\n  - ../../evil.yaml\nshared:\n  - get: L:A\n",
        [Module] = "shared:\n  - get: L:FUEL\n",
        [Extras] = "name: A350\naircraft: A350\n",
        ["Definitions/screens.yaml"] = "- aircraft: A350\n"
    };
    private bool _offline;
    private int _busy;

    private sealed class Page(GitHubProfilesTests test) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (test._offline) throw new HttpRequestException("offline");
            if (request.RequestUri!.AbsoluteUri == "https://api.github.com/repos/Lejoueur295/FS-Copilot-Extras/git/trees/main?recursive=1")
            {
                Assert.NotEmpty(request.Headers.UserAgent);
                if (test._busy-- > 0) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
                return Task.FromResult(new HttpResponseMessage { Content = new StringContent(
                    $$"""{"tree":[{{string.Join(',', test._page.Keys.Select(p => $$"""{"path":"{{p}}"}"""))}}]}""") });
            }
            const string start = "https://raw.githubusercontent.com/Lejoueur295/FS-Copilot-Extras/main/";
            var url = Uri.UnescapeDataString(request.RequestUri!.AbsoluteUri);
            Assert.StartsWith(start, url);
            Assert.DoesNotContain("evil", url);
            return Task.FromResult(test._page.TryGetValue(url[start.Length..], out var text)
                ? new HttpResponseMessage { Content = new ByteArrayContent(Encoding.UTF8.GetBytes(text)) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private GitHubProfiles New(string version = "1.5.1") => new(new HttpClient(new Page(this)), _folder, version);
    private async Task<string[]> Newer(string version = "1.5.1") =>
        (await New(version).Check("A350", "A350.yaml", CancellationToken.None) ?? []).Select(f => f.RelativePath).Order().ToArray();
    private string At(string path) => Path.Combine(_folder, path);
    private void Put(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(At(path))!);
        File.WriteAllText(At(path), text);
    }
    private void Install()
    {
        foreach (var (path, text) in _page.Where(p => p.Key.EndsWith(".yaml"))) Put(path, text.Replace("\n", "\r\n"));
    }

    public void Dispose() => Directory.Delete(_folder, true);

    // An app without any profile gets them all from the page, and not from the HTTP profile server.
    [Fact]
    public async Task Every_profile_comes_from_the_page()
    {
        _busy = 1;   // and it tries again
        _page["Definitions/readme.txt"] = "no";
        var all = await New().All(CancellationToken.None);
        Assert.Equal(["A350.yaml", "modules/fuel.yaml", "screens.yaml"], all.Select(f => f.RelativePath));
        Assert.Equal(_page[Module], Encoding.UTF8.GetString(all[1].Content));
    }

    [Fact]
    public async Task Cancelling_ends_it()
    {
        _offline = true;
        using var soon = new CancellationTokenSource(200);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => New().All(soon.Token));
    }

    [Fact]
    public async Task Same_files_with_other_line_ends_are_not_new()
    {
        Install();
        Assert.Empty(await Newer());
    }

    [Theory]
    [InlineData(Profile)]
    [InlineData(Extras)]
    [InlineData(Module)]
    public async Task A_change_on_the_page_is_offered_and_saved(string path)
    {
        Install();
        Assert.Empty(await Newer());
        _page[path] += "# changed\n";
        Assert.Equal([path], await Newer());

        Assert.True(New().Save((await New().Check("A350", "A350.yaml", CancellationToken.None))!));
        Assert.Equal(_page[path], File.ReadAllText(At(path)));
        Assert.False(File.Exists(At(path) + ".mine"));
        Assert.Empty(await Newer());
    }

    [Fact]
    public async Task A_pilots_own_change_is_not_offered_and_not_lost()
    {
        Install();
        Assert.Empty(await Newer());
        Put(Extras, "name: A350\naircraft: A350\n# mine\n");
        Assert.Empty(await Newer());

        _page[Extras] += "# theirs\n";
        Assert.Equal([Extras], await Newer());
        Assert.True(New().Save((await New().Check("A350", "A350.yaml", CancellationToken.None))!));
        Assert.Contains("# theirs", File.ReadAllText(At(Extras)));
        Assert.Contains("# mine", File.ReadAllText(At(Extras) + ".mine"));
    }

    [Fact]
    public async Task Files_for_a_newer_app_are_left_alone()
    {
        Install();
        _page[Profile] += "# changed\n";
        Assert.Empty(await Newer("1.5.0"));
        Assert.NotEmpty(await Newer());
        Assert.NotEmpty(await Newer("1.5.2"));
        Assert.NotEmpty(await Newer("1.10.0"));
        _page["FsCopilot/FsCopilot.csproj"] = "<Project></Project>";
        Assert.Empty(await Newer());
    }

    [Fact]
    public async Task Missing_files_are_offered()
    {
        Assert.Equal([Profile, Module, "Definitions/screens.yaml", Extras], await Newer());
    }

    [Fact]
    public async Task No_internet_or_no_profile_there_means_nothing_new()
    {
        Install();
        _offline = true;
        Assert.Empty(await Newer());
        _offline = false;
        _page.Remove(Extras);
        _page[Profile] += "# changed\n";
        Assert.Empty(await Newer());
    }

    [Fact]
    public async Task A_broken_Extras_file_changes_nothing()
    {
        Install();
        Assert.Empty(await Newer());
        _page[Profile] += "# changed\n";
        _page[Extras] = "name: A350\naircraft: A350\nnot_a_word: 1\n";
        var before = File.ReadAllText(At(Profile));
        Assert.False(New().Save((await New().Check("A350", "A350.yaml", CancellationToken.None))!));
        Assert.Equal(before, File.ReadAllText(At(Profile)));
        Assert.Empty(Directory.GetFiles(_folder, "*.new", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Same_word_twice_in_a_line_is_no_problem()
    {
        Install();
        _page[Profile] += "    set: a\n    set: b\n";
        _page[Module] += "# changed\n";
        Assert.Equal([Profile, Module], await Newer());
        Assert.True(New().Save((await New().Check("A350", "A350.yaml", CancellationToken.None))!));
        Assert.Empty(await Newer());
    }

    [Fact]
    public async Task Aircraft_the_page_does_not_have_are_left_to_the_public_server()
    {
        Assert.Null(await New().Check("Yak", null, CancellationToken.None));
        Assert.Null(await New("1.5.0").Check("A350", "A350.yaml", CancellationToken.None));
        _offline = true;
        Assert.NotNull(await New().Check("Yak", null, CancellationToken.None));
        _offline = false;
        _page["Definitions/Yak.yaml"] = "shared:\n  - get: L:A\n";
        Assert.Contains((await New().Check("Yak", null, CancellationToken.None))!, f => f.RelativePath == "Definitions/Yak.yaml");
    }
}

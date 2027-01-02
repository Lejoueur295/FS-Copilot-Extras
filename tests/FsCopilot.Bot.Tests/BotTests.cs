namespace FsCopilot.Bot.Tests;

using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;

public sealed class BotTests : IDisposable
{
    private const string Mine = "shared:\n  - get: L:A\n", Newer = "shared:\n  - get: L:A\n  - get: L:B\n";
    private const string Server = "10", CommandForum = "20", RocketForum = "30";
    private readonly Pretend _there = new();
    private readonly string _memory = Path.GetTempFileName();
    private readonly List<string> _log = [];
    private readonly Settings _set = new() { Server = Server, CommandChannel = CommandForum, RocketChannel = RocketForum, PublishBy = ["7"], RocketBy = ["8", "900"], Repository = "me/page", Keep = ["FNX_32X"] };
    private readonly Publisher _bot;

    public BotTests()
    {
        System.IO.File.Delete(_memory);
        var http = new HttpClient();
        _bot = new(new Discord(http, "secret", _log.Add, _there.At + "/d"), new GitHubPage(http, "secret", _there.At + "/g"), () => _set, _memory, _log.Add);
        _there.Repo["Definitions/microsoft_pc24.yaml"] = Mine;
        _there.Repo["Definitions/PMDG 777F.yaml"] = Mine;
        _there.Repo["Definitions/FNX_32X.yaml"] = Mine;
        _there.Repo["Definitions/wbsim_c152_Fairing.yaml"] = Mine;
        _there.Repo["Definitions/modules/fuel.yaml"] = Mine;
        _there.Repo["Extras/pmdg-777.yaml"] = "name: 777\naircraft: PMDG 777\n";
        _there.Repo["Extras/microsoft-pc24.yaml"] = "name: PC-24\naircraft: microsoft_pc24\n";
        _there.Parents["21"] = CommandForum;
        _there.Parents["31"] = RocketForum;
    }

    public void Dispose() { _there.Dispose(); System.IO.File.Delete(_memory); }

    private Task Command(JsonObject file, string who = "7", string parent = CommandForum, string role = "1", string name = "publish-profile")
    {
        var files = new JsonObject { ["1"] = file };
        return _bot.Happened("INTERACTION_CREATE", new JsonObject
        {
            ["type"] = 2, ["id"] = "5", ["token"] = "tok", ["channel_id"] = "21", ["channel"] = new JsonObject { ["parent_id"] = parent },
            ["member"] = new JsonObject { ["user"] = new JsonObject { ["id"] = who }, ["roles"] = new JsonArray(role) },
            ["data"] = new JsonObject { ["name"] = name, ["resolved"] = new JsonObject { ["attachments"] = files } }
        });
    }

    private Task RocketOn(string id, JsonObject file, string who = "8", string thread = "31", string emoji = "🚀")
    {
        _there.Posts[id] = new JsonObject { ["id"] = id, ["channel"] = thread, ["author"] = new JsonObject { ["id"] = "55" }, ["attachments"] = new JsonArray(file) };
        return _bot.Happened("MESSAGE_REACTION_ADD", new JsonObject
        {
            ["emoji"] = new JsonObject { ["name"] = emoji }, ["guild_id"] = Server, ["channel_id"] = thread, ["message_id"] = id, ["user_id"] = who,
            ["member"] = new JsonObject { ["roles"] = new JsonArray() }
        });
    }

    [Fact]
    public async Task Command_says_it_first_then_replaces_even_a_profile_with_extras()
    {
        await Command(_there.File("microsoft_pc24.yaml", Newer));
        Assert.Equal("✅ Profile microsoft_pc24 published by <@7>", Assert.Single(_there.Said));
        Assert.Equal(["ack", "say", "commit"], _there.Order);
        var now = _there.Repo["Definitions/microsoft_pc24.yaml"];
        Assert.StartsWith("# Original author: https://discord.com/channels/10/21/900\n# Updated: 20", now);
        Assert.EndsWith("\n\n" + Newer, now);
        Assert.Equal("microsoft_pc24 updated from Discord", Assert.Single(_there.Commits));
    }

    [Theory]
    [InlineData("shared:\n  - get: L:ONE\n    repair: yes\n", true)]
    [InlineData("pointer:\n  - Screen\nshared:\n  - get: L:ONE\n", true)]
    [InlineData("shared:\n  - get: L:ONE\n    set: 1 (>L:ONE)\n    skp: L:TWO\nmaster:\n  - get: L:TWO\nignore:\n  - X\n", false)]
    public async Task Marks_what_only_ours_can_load(string text, bool marked)
    {
        await Command(_there.File("marked.yaml", text));
        var now = _there.Repo["Definitions/marked.yaml"];
        Assert.EndsWith((marked ? "\n\n# extras: true\n" : "\n\n") + text, now);

        // downloaded from the page and sent again: still one marker, and nothing new
        await Command(_there.File("marked.yaml", now));
        await Command(_there.File("marked.yaml", text));
        Assert.Equal(now, _there.Repo["Definitions/marked.yaml"]);
        Assert.Single(_there.Commits);
    }

    [Fact]
    public async Task Marker_goes_below_the_links_of_other_authors()
    {
        const string other = "# Original author: https://discord.com/channels/10/77/5\n# Updated: 2026-01-01 00:00:00\n\n";
        await Command(_there.File("marked.yaml", other + "notes:\n  - x\nshared:\n  - get: L:ONE\n"));
        Assert.EndsWith("/77/5\n# Updated: 2026-01-01 00:00:00\n\n# extras: true\nnotes:\n  - x\nshared:\n  - get: L:ONE\n", _there.Repo["Definitions/marked.yaml"]);
    }

    [Theory]
    [InlineData("<!-- <Version>1.5.1</Version> --><Version>1.5.4</Version>", "local", false)]
    [InlineData("<Version>1.5.3</Version>", "local", true)]
    [InlineData("<Version>1.5.3</Version>", "passenger", false)]
    [InlineData("<Version>1.5.4</Version>", "passenger", true)]
    [InlineData("", "local", false)]
    public async Task Newer_words_wait_until_every_app_that_downloads_knows_them(string project, string word, bool published)
    {
        _there.Repo["FsCopilot/FsCopilot.csproj"] = project;
        await Command(_there.File("new.yaml", word == "local" ? "shared:\n  - local: L:ONE\n    get: L:ONE\n" : "shared:\n  - get: L:ONE\npassenger:\n  - get: L:TWO\n"));
        Assert.Equal(published, _there.Repo.ContainsKey("Definitions/new.yaml"));
        if (!published) Assert.StartsWith($"❌ Nothing was published: new needs FS Copilot {(word == "local" ? "1.5.2" : "1.5.4")}, and the profiles on GitHub still have to work in ", Assert.Single(_there.Said));
    }

    [Fact]
    public async Task Each_command_only_takes_its_own_kind()
    {
        const string extras = "name: PC-24\naircraft: microsoft_pc24\nweights: yes\n";
        await Command(_there.File("my_pc24.yaml", extras));
        await Command(_there.File("microsoft_pc24.yaml", Newer), name: "publish-extras");
        Assert.Equal(["❌ my_pc24 is an Extras file, use /publish-extras.", "❌ microsoft_pc24 is a profile, use /publish-profile."], _there.Said);
        Assert.Empty(_there.Commits);
        await Command(_there.File("my_pc24.yaml", extras), name: "publish-extras");
        Assert.Equal("✅ Extras file microsoft-pc24 published by <@7>", _there.Said[2]);
        Assert.Equal(extras, _there.Repo["Extras/microsoft-pc24.yaml"]);
        Assert.DoesNotContain("Extras/my_pc24.yaml", _there.Repo.Keys);
    }

    [Fact]
    public async Task Command_only_in_its_forum_and_only_for_people_on_the_list()
    {
        await Command(_there.File("microsoft_pc24.yaml", Newer), parent: "99");
        await Command(_there.File("microsoft_pc24.yaml", Newer), who: "6");
        Assert.Equal(2, _there.Said.Count);
        Assert.All(_there.Said, s => Assert.StartsWith("(only them)", s));
        Assert.Empty(_there.Commits);
        _set.PublishBy = ["1"];
        await Command(_there.File("microsoft_pc24.yaml", Newer), who: "6");
        Assert.Single(_there.Commits);
    }

    private Task RightClick(string who, string name, params JsonObject[] files) => _bot.Happened("INTERACTION_CREATE", new JsonObject
    {
        ["type"] = 2, ["id"] = "5", ["token"] = "tok", ["channel_id"] = "21", ["channel"] = new JsonObject { ["parent_id"] = CommandForum },
        ["member"] = new JsonObject { ["user"] = new JsonObject { ["id"] = who }, ["roles"] = new JsonArray() },
        ["data"] = new JsonObject
        {
            ["name"] = name, ["type"] = 3, ["target_id"] = "1234",
            ["resolved"] = new JsonObject { ["messages"] = new JsonObject { ["1234"] = new JsonObject { ["id"] = "1234", ["author"] = new JsonObject { ["id"] = "55" }, ["attachments"] = new JsonArray(files) } } }
        }
    });

    [Fact]
    public async Task Right_click_publishes_a_message_for_its_author()
    {
        await RightClick("6", "Publish profile", _there.File("microsoft_pc24.yaml", Newer));
        Assert.StartsWith("(only them)", Assert.Single(_there.Said));
        await RightClick("7", "Publish profile", _there.File("photo.png", "x"));
        Assert.Equal("❌ There's no .yaml file in that message.", _there.Said[1]);
        Assert.Empty(_there.Commits);
        JsonObject[] both() => [_there.File("photo.png", "x"), _there.File("microsoft_pc24.yaml", Newer), _there.File("microsoft-pc24.yaml", "name: PC-24\naircraft: microsoft_pc24\nweights: yes\n")];
        await RightClick("7", "Publish profile", both());
        Assert.Equal("✅ Profile microsoft_pc24 published by <@55>", _there.Said[2]);
        Assert.DoesNotContain("weights", _there.Repo["Extras/microsoft-pc24.yaml"]);
        await RightClick("7", "Publish Extras file", both());
        Assert.Equal("✅ Extras file microsoft-pc24 published by <@55>", _there.Said[3]);
        Assert.Contains("weights", _there.Repo["Extras/microsoft-pc24.yaml"]);
        Assert.Equal(2, _there.Commits.Count);
        Assert.StartsWith("# Original author: https://discord.com/channels/10/21/1234\n", _there.Repo["Definitions/microsoft_pc24.yaml"]);
    }

    [Fact]
    public async Task Answers_quickly()
    {
        await _bot.Happened("GUILD_CREATE", new JsonObject { ["id"] = Server });
        _there.Slow = 100;
        var times = new List<long>();
        foreach (var text in new[] { Newer, Newer + "# 2\n", Newer + "# 3\n" })
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var said = _there.Said.Count;
            var done = Command(_there.File("microsoft_pc24.yaml", text));
            while (_there.Said.Count == said) await Task.Delay(5);
            times.Add(clock.ElapsedMilliseconds);
            await done;
            times.Add(clock.ElapsedMilliseconds);
        }
        // one after the other it was 800 to 1000
        Assert.True(times[0] < 750, string.Join(" ", times));
    }

    [Fact]
    public void Channels_can_be_links()
    {
        var set = Settings.Parse("command_channel: https://discord.com/channels/10/20\nrocket_channel: \"30\"\n");
        Assert.Equal(("20", "30"), (set.CommandChannel, set.RocketChannel));
    }

    [Fact]
    public async Task Everyone_can_be_let_in_but_still_only_in_the_forum()
    {
        _set.PublishBy = Settings.Parse("publish_by: [everyone]").PublishBy;
        await Command(_there.File("microsoft_pc24.yaml", Newer), who: "6", parent: "99");
        Assert.Empty(_there.Commits);
        await Command(_there.File("microsoft_pc24.yaml", Newer), who: "6");
        Assert.Single(_there.Commits);
        await RocketOn("1000", _there.File("yak.yaml", Mine), who: "55");
        Assert.Single(_there.Commits);
    }

    [Theory]
    [InlineData("shared:\n  - get: L:A\n    colour: red\n", "line 3: FS Copilot doesn't know 'colour:'")]
    [InlineData("shared:\n  - get: L:A\n   set: x\n", "can't be read")]
    [InlineData("hello", "isn't a profile")]
    [InlineData("name: X\naircraft: X\nwheels: yes\n", "'wheels' is not known")]
    [InlineData("&a [*a]: 1\n", "a profile doesn't need")]
    [InlineData("? &a [ *a ]\n: 1\n", "a profile doesn't need")]
    public async Task Broken_files_are_refused_with_the_reason(string text, string reason)
    {
        await Command(_there.File("x.yaml", text));
        Assert.StartsWith("❌ x wasn't published: ", Assert.Single(_there.Said));
        Assert.Contains(reason, _there.Said[0]);
        Assert.Empty(_there.Commits);
    }

    [Fact]
    public async Task Same_word_twice_in_a_line_is_fine_like_in_the_app()
    {
        await Command(_there.File("x.yaml", "shared:\n  - get: L:A\n    set: a\n    set: b\n"));
        Assert.Single(_there.Commits);
    }

    [Theory]
    [InlineData("notes.txt")]
    [InlineData("..%2Fx.yaml")]
    public async Task Strange_names_are_refused(string name)
    {
        await Command(_there.File(name, Mine));
        Assert.StartsWith("❌", Assert.Single(_there.Said));
        Assert.Empty(_there.Commits);
    }

    [Fact]
    public async Task Command_corrects_its_message_when_github_refuses()
    {
        _there.Refuse = true;
        await Command(_there.File("microsoft_pc24.yaml", Newer));
        Assert.Equal(2, _there.Said.Count);
        Assert.Equal("❌ microsoft_pc24 wasn't published: the GitHub key isn't allowed to do that.", _there.Said[1]);
        Assert.Equal(Mine, _there.Repo["Definitions/microsoft_pc24.yaml"]);
    }

    [Fact]
    public async Task Tries_again_when_github_changed_in_between()
    {
        _there.MoveAway = 2;
        await Command(_there.File("microsoft_pc24.yaml", Newer));
        Assert.Single(_there.Said);
        Assert.Single(_there.Commits);
    }

    [Fact]
    public async Task Sees_what_somebody_changed_on_github_since_the_last_time()
    {
        await RocketOn("1000", _there.File("yak.yaml", Mine));
        _there.Push("Extras/yak.yaml", "name: Yak\naircraft: yak\n");
        await RocketOn("1001", _there.File("yak.yaml", Newer));
        Assert.Single(_there.Commits);
        Assert.EndsWith(Mine, _there.Repo["Definitions/yak.yaml"]);
    }

    [Fact]
    public async Task Same_version_is_not_published_twice()
    {
        await Command(_there.File("microsoft_pc24.yaml", Mine));
        Assert.Equal("That's already the version on GitHub.", Assert.Single(_there.Said));
        Assert.Empty(_there.Commits);
    }

    [Fact]
    public async Task Rocket_publishes_a_new_and_an_existing_aircraft_for_its_author()
    {
        await RocketOn("1000", _there.File("SD_Yak40_MSFS.yaml", "include:\n  - modules/fuel.yaml\n  - modules/none.yaml\n" + Mine));
        await RocketOn("1001", _there.File("wbsim_c152_fairing.yaml", Newer));
        Assert.Empty(_there.Said);      // nothing in the forum, only in the log
        Assert.Contains("Post 1000: ✅ Profile SD_Yak40_MSFS published by <@55>\nNew on GitHub: SD_Yak40_MSFS\nNot on GitHub, so that part won't work: modules/none.yaml", _log);
        Assert.Contains("Post 1001: ✅ Profile wbsim_c152_Fairing published by <@55>", _log);
        Assert.StartsWith("# Original author: https://discord.com/channels/10/31/1001\n", _there.Repo["Definitions/wbsim_c152_Fairing.yaml"]);
        Assert.DoesNotContain("Definitions/wbsim_c152_fairing.yaml", _there.Repo.Keys);
    }

    [Theory]
    [InlineData("microsoft_pc24.yaml")]
    [InlineData("PMDG_777F.yaml")]
    [InlineData("PMDG_777-200ER.yaml")]
    [InlineData("FNX_32X.yaml")]
    [InlineData("fuel.yaml")]
    [InlineData("gsx.yaml")]
    public async Task Rocket_never_touches_ours_with_more_options(string name)
    {
        var before = _there.Repo.ToDictionary();
        await RocketOn("1000", _there.File(name, Newer));
        Assert.Empty(_there.Said);
        Assert.Equal(before, _there.Repo);
    }

    // with the real Extras files, and nothing under keep:
    [Theory]
    [InlineData("FNX_32X")]
    [InlineData("A350")]
    [InlineData("inibuilds-a340")]
    [InlineData("inibuilds-a380")]
    [InlineData("microsoft-aircraft-c17")]
    [InlineData("microsoft_pc12_ngx")]
    [InlineData("microsoft_pc24")]
    [InlineData("synaptic_a220")]
    [InlineData("PMDG_777-200ER")]
    [InlineData("PMDG_777-200LR")]
    [InlineData("PMDG_777-300ER")]
    [InlineData("PMDG_777F")]
    public async Task An_Extras_file_is_enough_to_be_safe(string name)
    {
        _set.Keep = [];
        foreach (var file in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "Extras"), "*.yaml"))
            _there.Repo["Extras/" + Path.GetFileName(file)] = System.IO.File.ReadAllText(file);
        await RocketOn("1000", _there.File(name + ".yaml", Newer));
        Assert.Empty(_there.Said);
        Assert.Empty(_there.Commits);
        Assert.Contains("ours has more options", Assert.Single(_log));
    }

    // stored:, prefix:, while: with router:, and a display's follow: with its two lights
    [Fact]
    public async Task Extras_can_use_everything_the_app_knows_now()
    {
        const string text = """
            aircraft: xjet
            screens:
              wasm: {gauge: DU, follow: yes, captain: L:LEFT, first_officer: L:RIGHT}
              tabs: {screen: TAB, router: react, while: nav}
            session:
              simbrief: {screens: TAB, stored: SB_ID, prefix: X_, event: SAID}
              page_values:
                screens: TAB
                prefix: X_
                event: SAID
                stored: {UNIT: "true"}
            """;
        await Command(_there.File("xjet.yaml", text), name: "publish-extras");
        Assert.Equal("✅ Extras file xjet published by <@7>\nNew on GitHub: xjet", Assert.Single(_there.Said));
        Assert.Contains("Extras/xjet.yaml", _there.Repo.Keys);
    }

    [Fact]
    public void All_our_own_files_can_be_published()
    {
        var root = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..");
        // gsx and screens are lists for the app itself, no profiles
        var bad = new[] { "Extras", "Definitions" }.SelectMany(f => Directory.GetFiles(Path.Combine(root, f), "*.yaml"))
            .Where(f => Path.GetFileName(f) is not ("gsx.yaml" or "screens.yaml"))
            .Select(f => ProfileFile.Read(Path.GetFileNameWithoutExtension(f), System.IO.File.ReadAllBytes(f))).Where(f => f.Problem is not null);
        Assert.Empty(bad.Select(f => $"{f.Name}: {f.Problem}"));
    }

    [Fact]
    public async Task Other_rockets_channels_and_emojis_do_nothing()
    {
        _there.Parents["41"] = "40";
        await RocketOn("1000", _there.File("a.yaml", Mine), who: "55");
        await RocketOn("1001", _there.File("a.yaml", Mine), thread: "41");
        await RocketOn("1002", _there.File("a.yaml", Mine), emoji: "👍");
        await RocketOn("1003", _there.File("a.txt", Mine));
        await RocketOn("1004", _there.File("a.yaml", "broken: [")); 
        await RocketOn("1005", _there.File("a.yaml", "name: X\naircraft: X\n"));
        Assert.Empty(_there.Said);
        Assert.Empty(_there.Commits);
    }

    [Fact]
    public async Task Rocket_counts_once_and_never_goes_back_to_an_older_post()
    {
        await RocketOn("1005", _there.File("yak.yaml", Newer));
        await RocketOn("1005", _there.File("yak.yaml", Newer + "  - get: L:C\n"));
        await RocketOn("1001", _there.File("yak.yaml", Mine));
        Assert.Empty(_there.Said);
        Assert.Single(_there.Commits);
        Assert.EndsWith(Newer, _there.Repo["Definitions/yak.yaml"]);
    }

    [Fact]
    public async Task Catches_up_with_rockets_given_while_it_was_off()
    {
        await System.IO.File.WriteAllTextAsync(_memory, "1\n");
        var recent = (ulong)(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 1420070400000) << 22;
        string id = recent.ToString(), older = (recent - 5).ToString();
        foreach (var (m, text) in new[] { (id, Newer), (older, Mine) })
            _there.Posts[m] = new JsonObject { ["id"] = m, ["channel"] = "31", ["author"] = new JsonObject { ["id"] = "55" }, ["attachments"] = new JsonArray(_there.File("yak.yaml", text)), ["reactions"] = new JsonArray(new JsonObject { ["emoji"] = new JsonObject { ["name"] = "🚀" } }) };
        _there.Active = [new JsonObject { ["id"] = "31", ["parent_id"] = RocketForum, ["last_message_id"] = id }];
        _there.Fans = "[{\"id\":\"3\"}]";
        await _bot.Happened("GUILD_CREATE", new JsonObject { ["id"] = Server });
        Assert.Empty(_there.Commits);
        _there.Roles = "[\"900\"]";
        await _bot.Happened("GUILD_CREATE", new JsonObject { ["id"] = Server });
        await _bot.Happened("GUILD_CREATE", new JsonObject { ["id"] = Server });
        Assert.Equal(2, _there.Commits.Count);
        Assert.EndsWith(Newer, _there.Repo["Definitions/yak.yaml"]);
    }

    [Fact]
    public void Heads_do_not_pile_up_but_other_authors_stay()
    {
        const string old = "# Original author: https://discord.com/channels/10/31/5\n# Updated: 2026-01-01 00:00:00\n\n";
        const string other = "# Original author: https://discord.com/channels/10/77/6\n# Updated: 2026-01-01 00:00:00\n\n";
        var text = ProfileFile.WithHead(old + "\n\n" + other + "# made by me\n" + Mine, "10", "31", "9", new(2026, 12, 31, 1, 2, 3));
        Assert.Equal("# Original author: https://discord.com/channels/10/31/9\n# Updated: 2026-12-31 01:02:03\n\n" + other + "# made by me\n" + Mine, text);
        Assert.Equal(9ul, ProfileFile.MessageOf(text));
        Assert.Equal(("# made by me\n" + Mine).Trim(), ProfileFile.WithoutHead(text));
    }

    [Fact]
    public async Task Connection_comes_back_after_a_cut()
    {
        var heard = new List<string>();
        using var stop = new CancellationTokenSource();
        var listening = new Discord(new HttpClient(), "secret", _log.Add, _there.At + "/d").Listen((what, _) => { lock (heard) heard.Add(what); }, stop.Token);
        await Until(() => heard.Contains("READY"));
        await Until(() => _there.Heard.Count(h => (int)h["op"]! == 1) > 2);
        _there.Gateway!.Abort();
        await Until(() => heard.Contains("RESUMED"));
        lock (_there.Heard) Assert.Equal("S", (string?)_there.Heard.Last(h => (int)h["op"]! == 6)["d"]!["session_id"]);
        stop.Cancel();
        await listening.WaitAsync(TimeSpan.FromSeconds(5));

        async Task Until(Func<bool> done)
        {
            for (var i = 0; i < 100; i++) { lock (heard) lock (_there.Heard) if (done()) return; await Task.Delay(100); }
            Assert.Fail("waited too long: " + string.Join(" | ", _log));
        }
    }

    [Fact]
    public async Task Says_what_to_turn_on_when_discord_hides_messages()
    {
        var bot = new Discord(new HttpClient(), "secret", _log.Add, _there.At + "/d");
        var listening = bot.Listen((what, _) => { if (what == "READY") _there.Gateway!.CloseOutputAsync((WebSocketCloseStatus)4014, "", default); }, default);
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => listening.WaitAsync(TimeSpan.FromSeconds(8)));
        Assert.Contains("Message Content Intent", e.Message);
    }

    [Fact]
    public async Task A_test_branch_is_made_once_and_main_never()
    {
        var page = new GitHubPage(new HttpClient(), "secret", _there.At + "/g");
        Assert.False(await page.MakeBranch("me/page", "main"));
        Assert.True(await page.MakeBranch("me/page", "bot-test"));
        Assert.False(await page.MakeBranch("me/page", "bot-test"));
        Assert.Equal(["main", "bot-test2", "bot-test"], _there.Branches);
    }

    [Fact]
    public async Task Files_come_only_from_discord() =>
        await Assert.ThrowsAsync<InvalidOperationException>(() => new Discord(new HttpClient(), "", _log.Add).Download("https://example.com/a.yaml", 10));

    [Fact]
    public void The_settings_file_in_the_package_can_be_read()
    {
        var file = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "FsCopilot.Bot", "settings.yaml");
        var set = Settings.Parse(System.IO.File.ReadAllText(file));
        Assert.Equal("1587967451185021028", set.CommandChannel);
        Assert.Equal("1454271762534764756", set.RocketChannel);
        Assert.Empty(set.PublishBy ?? []);
        Assert.Equal(["FNX_32X"], set.Keep ?? []);
        Assert.Equal("Keys", new Keys("a", "b").ToString());
    }
}

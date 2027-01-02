namespace FsCopilot.Bot;

using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FsCopilot.Simulation;

/// <summary>What the bot does: publish commands in one forum, posts with a yaml and a 🚀 in the other.</summary>
public sealed partial class Publisher(Discord discord, GitHubPage page, Func<Settings> settings, string memory, Action<string> log)
{
    private const string Rocket = "🚀";
    // typed commands, and the same two with a right click on a message somebody already posted
    private const string Profile = "publish-profile", Extras = "publish-extras", OnProfile = "Publish profile", OnExtras = "Publish Extras file";
    private const int Biggest = 1024 * 1024;

    private readonly SemaphoreSlim _one = new(1);
    private readonly Dictionary<string, string?> _parents = [];
    private string _app = "";

    // ---- what Discord tells ----

    public async Task Happened(string what, JsonNode d)
    {
        var set = settings();
        switch (what)
        {
            case "READY":
                _app = (string)d["application"]!["id"]!;
                log($"Connected as {(string?)d["user"]?["username"]}");
                if (d["guilds"]?.AsArray().Any(g => (string?)g!["id"] == set.Server) != true)
                    log($"The bot isn't on the server yet. Its admin can add it with https://discord.com/oauth2/authorize?client_id={_app}&scope=bot+applications.commands&permissions=274877975552");
                break;
            case "GUILD_CREATE" when (string?)d["id"] == set.Server:
                await discord.Send(HttpMethod.Put, $"/applications/{_app}/guilds/{set.Server}/commands", new JsonArray(
                    Typed(Profile, "Put a profile on GitHub", "The profile (.yaml)"), Typed(Extras, "Put an Extras file on GitHub", "The Extras file (.yaml)"),
                    new JsonObject { ["type"] = 3, ["name"] = OnProfile }, new JsonObject { ["type"] = 3, ["name"] = OnExtras }));
                log($"/{Profile} and /{Extras} are ready, or right click on a message > Apps");
                await Warm(set);
                await CatchUp(set);
                break;
            case "INTERACTION_CREATE" when (int)d["type"]! == 2 && (string?)d["data"]!["name"] is Profile or Extras or OnProfile or OnExtras:
                await Publish(set, d);
                break;
            case "MESSAGE_REACTION_ADD" when ((string?)d["emoji"]!["name"]) == Rocket && ((string?)d["guild_id"]) == set.Server:
                if (!await Inside((string)d["channel_id"]!, set.RocketChannel)) break;
                var who = (string)d["user_id"]!;
                if (Settings.Listed(set.RocketBy, who, Roles(d["member"]))) await FromPost(set, (string)d["channel_id"]!, (string)d["message_id"]!);
                else log($"🚀 of {who} doesn't count, that ID isn't in rocket_by");
                break;
        }
    }

    private static JsonObject Typed(string name, string about, string file) => new()
    {
        ["name"] = name, ["type"] = 1, ["description"] = about,
        ["options"] = new JsonArray(new JsonObject { ["type"] = 11, ["name"] = "file", ["description"] = file, ["required"] = true })
    };

    private static string[] Roles(JsonNode? member) => member?["roles"]?.AsArray().Select(r => (string)r!).ToArray() ?? [];

    // The forum itself, or a post in it.
    private async Task<bool> Inside(string channel, string forum)
    {
        if (channel == forum) return true;
        if (!_parents.TryGetValue(channel, out var parent))
            _parents[channel] = parent = (string?)(await discord.Send(HttpMethod.Get, $"/channels/{channel}"))!["parent_id"];
        return parent == forum;
    }

    // ---- commands ----

    private async Task Publish(Settings set, JsonNode d)
    {
        var extras = (string)d["data"]!["name"]! is Extras or OnExtras;
        var who = (string)(d["member"]?["user"]?["id"] ?? d["user"]!["id"])!;
        var channel = (string)d["channel_id"]!;
        var answer = $"/interactions/{(string)d["id"]!}/{(string)d["token"]!}/callback";
        var there = channel == set.CommandChannel || (string?)d["channel"]?["parent_id"] == set.CommandChannel;
        var no = !there ? $"Publishing only works in <#{set.CommandChannel}>."
            : !Settings.Listed(set.PublishBy, who, Roles(d["member"])) ? "You can't publish profiles yet, ask the one who runs this bot to add you."
            : null;
        if (no is not null)
        {
            log($"Command of {who} refused: {(there ? "that ID isn't in publish_by" : "wrong channel")}");
            await discord.Send(HttpMethod.Post, answer, new JsonObject { ["type"] = 4, ["data"] = new JsonObject { ["content"] = no, ["flags"] = 64 } }, signed: false);
            return;
        }
        // while Discord gets its answer, GitHub can already tell what's there
        var look = Early(set);
        // Discord only waits 3 seconds for a first answer
        await discord.Send(HttpMethod.Post, answer, new JsonObject { ["type"] = 5 }, signed: false);
        var mine = $"/webhooks/{_app}/{(string)d["token"]!}/messages/@original";
        async Task<string> Say(string text) => (string)(await discord.Send(HttpMethod.Patch, mine, Message(text), signed: false))!["id"]!;

        await _one.WaitAsync();
        try
        {
            var files = new List<ProfileFile>();
            string? link = null;
            if ((string?)d["data"]!["target_id"] is { } id)
            {
                var post = d["data"]!["resolved"]!["messages"]![id]!;
                foreach (var sent in post["attachments"]!.AsArray().Where(a => IsYaml((string)a!["filename"]!))) files.Add(await Fetch(sent!));
                // both in one message: only the kind that was asked for
                if (files.Any(f => f.IsExtras == extras)) files.RemoveAll(f => f.IsExtras != extras && f.Problem is null);
                if (files.Count == 0) { await Say("❌ There's no .yaml file in that message."); return; }
                (link, who) = (id, (string)post["author"]!["id"]!);
            }
            else foreach (var sent in d["data"]!["resolved"]!["attachments"]!.AsObject()) files.Add(await Fetch(sent.Value!));
            if (files.FirstOrDefault(f => f.Problem is not null) is { } bad)
            {
                log($"{bad.Name} not published: {bad.Problem}");
                await Say($"❌ {bad.Name} wasn't published: {bad.Problem}.");
                return;
            }
            if (files.FirstOrDefault(f => f.IsExtras != extras) is { } other)
            {
                await Say(extras ? $"❌ {other.Name} is a profile, use /{Profile}." : $"❌ {other.Name} is an Extras file, use /{Extras}.");
                return;
            }
            await Put(set, files, channel, who, Say, link, look: look);
        }
        catch (Exception e)
        {
            log($"Command: {e.Message}");
            await Say($"❌ Nothing was published: {e.Message}.");
        }
        finally { _one.Release(); }
    }

    // ---- posts with a 🚀 ----

    private async Task FromPost(Settings set, string channel, string id)
    {
        await _one.WaitAsync();
        try
        {
            if (Remembered().Contains(id)) return;
            var look = Early(set);
            var post = (await discord.Send(HttpMethod.Get, $"/channels/{channel}/messages/{id}"))!;
            var sent = post["attachments"]!.AsArray().Where(a => IsYaml((string)a!["filename"]!)).ToArray();
            if (sent.Length == 0) return;

            var fetched = Task.WhenAll(sent.Select(one => Fetch(one!)));
            var now = await look;
            var better = await WithExtras(set, now);
            var files = new List<ProfileFile>();
            foreach (var file in await fetched)
            {
                var path = PathOf(file, now, better);
                string? why = file.Problem;
                if (why is null && file.IsExtras) why = $"Extras files only come from /{Extras}";
                if (why is null && (now.Files.Keys.Any(f => f.Equals($"Definitions/modules/{file.Name}.yaml", StringComparison.OrdinalIgnoreCase)) || Same(file.Name, "gsx") || Same(file.Name, "screens")))
                    why = "that's a file other profiles use";
                if (why is null && IsKept(set, better, file.Name)) why = "ours has more options";
                if (why is null && now.Files.ContainsKey(path) && ProfileFile.MessageOf(await page.Text(set.Repository, now, path)) > ulong.Parse(id)) why = "the one on GitHub is newer";
                if (why is null) files.Add(file);
                else log($"{file.Name} left alone: {why}");
            }
            if (files.Count > 0)
            {
                string? mine = null;
                await Put(set, files, channel, (string)post["author"]!["id"]!, async text =>
                {
                    var body = Message(text);
                    if (mine is null) body["message_reference"] = new JsonObject { ["message_id"] = id, ["fail_if_not_exists"] = false };
                    var said = await discord.Send(mine is null ? HttpMethod.Post : HttpMethod.Patch, $"/channels/{channel}/messages" + (mine is null ? "" : "/" + mine), body);
                    return mine = (string)said!["id"]!;
                }, id, quiet: true, look: look);
            }
            Remember(id);
        }
        catch (Exception e) { log($"Post {id}: {e.Message}"); }
        finally { _one.Release(); }
    }

    // Posts that got their 🚀 while the bot was off. Never older than its first start, or two weeks.
    private async Task CatchUp(Settings set)
    {
        var from = Math.Max(FirstStart(), Snowflake(DateTimeOffset.UtcNow.AddDays(-14)));
        var threads = (await discord.Send(HttpMethod.Get, $"/guilds/{set.Server}/threads/active"))!["threads"]!.AsArray().Where(t => (string?)t!["parent_id"] == set.RocketChannel || (string?)t["id"] == set.RocketChannel).ToList();
        try { threads.AddRange((await discord.Send(HttpMethod.Get, $"/channels/{set.RocketChannel}/threads/archived/public?limit=100"))!["threads"]!.AsArray()); }
        catch (DiscordRefused e) { log($"Older posts not looked at: {e.Message}"); }

        var waiting = new SortedDictionary<ulong, string>();
        foreach (var thread in threads.Where(t => ulong.TryParse((string?)t!["last_message_id"], out var last) && last >= from))
        {
            var channel = (string)thread!["id"]!;
            foreach (var post in (await discord.Send(HttpMethod.Get, $"/channels/{channel}/messages?limit=100"))!.AsArray())
                if (ulong.Parse((string)post!["id"]!) >= from && post["attachments"]!.AsArray().Any(a => IsYaml((string)a!["filename"]!))
                    && post["reactions"]?.AsArray().Any(r => (string?)r!["emoji"]?["name"] == Rocket) == true && !Remembered().Contains((string)post["id"]!))
                    waiting[ulong.Parse((string)post["id"]!)] = channel;
        }
        foreach (var (id, channel) in waiting)
        {
            _parents[channel] = set.RocketChannel;
            var fans = (await discord.Send(HttpMethod.Get, $"/channels/{channel}/messages/{id}/reactions/{Uri.EscapeDataString(Rocket)}?limit=100"))!.AsArray().Select(u => (string)u!["id"]!).ToArray();
            var counts = fans.Any(f => Settings.Listed(set.RocketBy, f, []));
            foreach (var fan in counts ? [] : fans)
            {
                try { counts = Settings.Listed(set.RocketBy, fan, Roles(await discord.Send(HttpMethod.Get, $"/guilds/{set.Server}/members/{fan}"))); }
                catch (DiscordRefused) { /* left the server */ }
                if (counts) break;
            }
            if (counts) await FromPost(set, channel, id.ToString());
        }
    }

    // ---- GitHub ----

    // Says it first, like the other bot, and corrects that if GitHub then refuses.
    private async Task Put(Settings set, List<ProfileFile> files, string channel, string who, Func<string, Task<string>> say, string? link = null, bool quiet = false, Task<GitHubPage.Snapshot>? look = null)
    {
        string? said = null;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var now = await (attempt == 1 && look is not null ? look : page.Look(set.Repository, set.Branch));
                var better = await WithExtras(set, now);
                if (files.MaxBy(f => f.Needs) is { Needs: { } needs } ahead && await Oldest(set, now) is var oldest && oldest < needs)
                {
                    log($"{ahead.Name} not published: needs {needs}, profiles on GitHub are for {oldest} and up");
                    await say($"❌ Nothing was published: {ahead.Name} needs FS Copilot {needs}, and the profiles on GitHub still have to work in {oldest}.");
                    return;
                }
                var places = files.Select(f => (file: f, path: PathOf(f, now, better))).ToList();
                if (places.Select(p => p.path).Distinct().Count() < places.Count) { await say("❌ Nothing was published: that's the same file twice."); return; }
                for (var i = places.Count - 1; i >= 0; i--)
                    if (now.Files.ContainsKey(places[i].path) && ProfileFile.WithoutHead(await page.Text(set.Repository, now, places[i].path)) == ProfileFile.WithoutHead(places[i].file.Marked())) places.RemoveAt(i);
                if (places.Count == 0)
                {
                    if (!quiet) await say("That's already the version on GitHub.");
                    return;
                }

                said ??= await say(Published(places.Select(p => (p.file, p.path)).ToList(), now, who));
                var changes = places.ToDictionary(p => p.path, p => p.file.IsExtras ? p.file.Text : ProfileFile.WithHead(p.file.Marked(), set.Server, channel, link ?? said, DateTime.UtcNow));
                await page.Commit(set.Repository, set.Branch, now, changes, $"{string.Join(", ", places.Select(p => NameOf(p.path)))} updated from Discord");
                log($"Published {string.Join(", ", changes.Keys)}");
                return;
            }
            catch (GitHubPage.Moved) when (attempt < 4) { await Task.Delay(300 * attempt); }
            catch (Exception e) when (said is not null)
            {
                var why = e is GitHubPage.Moved ? "GitHub kept changing, try again" : e.Message;
                log($"Not published: {why}");
                await say($"❌ {string.Join(", ", files.Select(f => f.Name))} wasn't published: {why}.");
                if (quiet) throw;
                return;
            }
        }
    }

    private static string Published(List<(ProfileFile file, string path)> files, GitHubPage.Snapshot now, string who)
    {
        string List(bool extras, string one, string more)
        {
            var names = files.Where(f => f.file.IsExtras == extras).Select(f => NameOf(f.path)).ToArray();
            return names.Length == 0 ? "" : $"{(names.Length == 1 ? one : more)} {string.Join(", ", names)}";
        }
        var what = new[] { List(false, "Profile", "Profiles"), List(true, "Extras file", "Extras files") }.Where(w => w.Length > 0);
        var text = $"✅ {string.Join(" and ", what)} published by <@{who}>";
        var fresh = files.Where(f => !now.Files.ContainsKey(f.path)).Select(f => NameOf(f.path)).ToArray();
        if (fresh.Length > 0) text += $"\nNew on GitHub: {string.Join(", ", fresh)}";
        var missing = files.SelectMany(f => f.file.Includes).Distinct().Where(i => !now.Files.ContainsKey("Definitions/" + i)).ToArray();
        if (missing.Length > 0) text += $"\nNot on GitHub, so that part won't work: {string.Join(", ", missing)}";
        return text;
    }

    private static JsonObject Message(string text) => new() { ["content"] = text, ["allowed_mentions"] = new JsonObject { ["parse"] = new JsonArray("users") } };

    private sealed record Extra(string Path, IReadOnlyList<string> Aircraft);

    private async Task<List<Extra>> WithExtras(Settings set, GitHubPage.Snapshot now) =>
        (await Task.WhenAll(now.Files.Keys.Where(p => p.StartsWith("Extras/") && p.EndsWith(".yaml")).Select(async path =>
            new Extra(path, ExtraAircraft.Parse(await page.Text(set.Repository, now, path), NameOf(path)).Folders)))).ToList();

    // Same as the app reads it: the first version in there is the oldest one that downloads these profiles.
    private async Task<System.Version> Oldest(Settings set, GitHubPage.Snapshot now)
    {
        const string project = "FsCopilot/FsCopilot.csproj";
        var found = now.Files.ContainsKey(project) ? VersionRegex().Match(await page.Text(set.Repository, now, project)).Groups[1].Value : "";
        return System.Version.TryParse(found, out var version) ? version : new(1, 5, 1);
    }

    [GeneratedRegex("<Version>(.+?)</Version>")]
    private static partial Regex VersionRegex();

    private Task<GitHubPage.Snapshot> Early(Settings set)
    {
        var look = page.Look(set.Repository, set.Branch);
        // if it fails and nobody asks anymore, that's fine
        _ = look.ContinueWith(t => t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        return look;
    }

    // Read once at the start, so the first one isn't slower than the others.
    private async Task Warm(Settings set)
    {
        try { await Task.WhenAll(page.Me(), WithExtras(set, await page.Look(set.Repository, set.Branch))); }
        catch (Exception e) { log($"GitHub: {e.Message}"); }
    }

    // The app finds an Extras file the same way: part of the aircraft's name.
    private static bool IsKept(Settings set, List<Extra> better, string name) =>
        (set.Keep ?? []).Any(k => Same(k, name)) || better.SelectMany(b => b.Aircraft).Any(a => Plain(name).Contains(Plain(a)));

    // Discord turns spaces into underscores, so an existing file is found without looking at those.
    private static string PathOf(ProfileFile file, GitHubPage.Snapshot now, List<Extra> better)
    {
        var folder = file.IsExtras ? "Extras/" : "Definitions/";
        return now.Files.Keys.FirstOrDefault(p => p.StartsWith(folder) && p.EndsWith(".yaml") && p.IndexOf('/', folder.Length) < 0 && Same(NameOf(p), file.Name))
            ?? (file.IsExtras ? better.FirstOrDefault(b => b.Aircraft.Any(a => file.Aircraft.Any(f => Same(a, f))))?.Path : null)
            ?? $"{folder}{file.Name}.yaml";
    }

    private static string NameOf(string path) => Path.GetFileNameWithoutExtension(path);
    private static string Plain(string name) => name.Replace(' ', '_').ToLowerInvariant();
    private static bool Same(string a, string b) => Plain(a) == Plain(b);

    // ---- files on Discord ----

    private static bool IsYaml(string name) => name.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".yml", StringComparison.OrdinalIgnoreCase);

    // "microsoft_pc24 (1)": a second download of the same file
    [GeneratedRegex(@"[ _]?\(\d+\)$")]
    private static partial Regex CopyRegex();

    private async Task<ProfileFile> Fetch(JsonNode sent)
    {
        var name = (string)sent["filename"]!;
        if (!IsYaml(name)) return new() { Name = name, Text = "" , Unusable = "it isn't a .yaml file" };
        if ((int)sent["size"]! > Biggest) return new() { Name = name, Text = "", Unusable = "the file is too big" };
        // the real name, when Discord had to change it
        if ((string?)sent["title"] is { Length: > 0 } title) name = IsYaml(title) ? title : title + ".yaml";
        return ProfileFile.Read(CopyRegex().Replace(NameOf(name), ""), await discord.Download((string)sent["url"]!, Biggest));
    }

    // ---- what is done already ----

    private static ulong Snowflake(DateTimeOffset time) => (ulong)(time.ToUnixTimeMilliseconds() - 1420070400000) << 22;

    // First line: since when. Then the posts that are done.
    private HashSet<string> Remembered() => File.Exists(memory) ? File.ReadAllLines(memory).Skip(1).ToHashSet() : [];
    private void Remember(string id) { FirstStart(); File.AppendAllText(memory, id + Environment.NewLine); }
    private ulong FirstStart()
    {
        if (!File.Exists(memory)) File.WriteAllText(memory, Snowflake(DateTimeOffset.UtcNow) + Environment.NewLine);
        return ulong.Parse(File.ReadLines(memory).First());
    }
}

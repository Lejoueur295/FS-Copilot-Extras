namespace FsCopilot.Bot;

using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

/// <summary>Reads our GitHub page and puts several files on it in one commit.</summary>
public sealed class GitHubPage(HttpClient http, string key, string api = "https://api.github.com")
{
    public sealed record Snapshot(string Commit, string Tree, IReadOnlyDictionary<string, string> Files);
    // Somebody else changed the page in between: look again.
    public sealed class Moved : Exception;

    private readonly ConcurrentDictionary<string, string> _read = [];
    private Snapshot? _last;

    public async Task<bool> CanWrite(string repository) =>
        (await Send(HttpMethod.Get, $"/repos/{repository}"))["permissions"]?["push"]?.GetValue<bool>() == true;

    // A branch to try things on: made from main the first time. The app only looks at main.
    public async Task<bool> MakeBranch(string repository, string branch)
    {
        var there = (await Send(HttpMethod.Get, $"/repos/{repository}/git/matching-refs/heads/{branch}")).AsArray();
        if (there.Any(r => (string?)r!["ref"] == $"refs/heads/{branch}")) return false;
        var main = (string)(await Send(HttpMethod.Get, $"/repos/{repository}/git/ref/heads/main"))["object"]!["sha"]!;
        await Send(HttpMethod.Post, $"/repos/{repository}/git/refs", new JsonObject { ["ref"] = $"refs/heads/{branch}", ["sha"] = main });
        return true;
    }

    public async Task<Snapshot> Look(string repository, string branch)
    {
        var commit = (string)(await Send(HttpMethod.Get, $"/repos/{repository}/git/ref/heads/{branch}"))["object"]!["sha"]!;
        // nothing changed there since the last time
        if (_last is { } last && last.Commit == commit) return last;
        var about = Send(HttpMethod.Get, $"/repos/{repository}/git/commits/{commit}");
        var all = await Send(HttpMethod.Get, $"/repos/{repository}/git/trees/{commit}?recursive=1");
        var tree = (string)(await about)["tree"]!["sha"]!;
        if (all["truncated"]?.GetValue<bool>() == true) throw new InvalidOperationException("GitHub didn't send the whole list of files");
        return _last = new(commit, tree, all["tree"]!.AsArray().Where(f => (string?)f!["type"] == "blob")
            .ToDictionary(f => (string)f!["path"]!, f => (string)f!["sha"]!));
    }

    public async Task<string> Text(string repository, Snapshot page, string path)
    {
        var sha = page.Files[path];
        if (_read.TryGetValue(sha, out var text)) return text;
        var blob = await Send(HttpMethod.Get, $"/repos/{repository}/git/blobs/{sha}");
        return _read[sha] = Encoding.UTF8.GetString(Convert.FromBase64String(((string)blob["content"]!).Replace("\n", ""))).TrimStart('\uFEFF');
    }

    public async Task Commit(string repository, string branch, Snapshot page, IReadOnlyDictionary<string, string> files, string message)
    {
        // only ever profiles and Extras files
        foreach (var path in files.Keys)
            if (path.Split('/') is not [("Definitions" or "Extras"), var name] || !name.EndsWith(".yaml")) throw new InvalidOperationException($"{path} isn't a profile");

        var tree = await Send(HttpMethod.Post, $"/repos/{repository}/git/trees", new JsonObject
        {
            ["base_tree"] = page.Tree,
            ["tree"] = new JsonArray(files.Select(f => (JsonNode)new JsonObject { ["path"] = f.Key, ["mode"] = "100644", ["type"] = "blob", ["content"] = f.Value }).ToArray())
        });
        var commit = await Send(HttpMethod.Post, $"/repos/{repository}/git/commits", new JsonObject
        {
            ["message"] = message, ["tree"] = (string)tree["sha"]!, ["parents"] = new JsonArray(page.Commit), ["author"] = await Me(), ["committer"] = await Me()
        });
        await Send(HttpMethod.Patch, $"/repos/{repository}/git/refs/heads/{branch}", new JsonObject { ["sha"] = (string)commit["sha"]!, ["force"] = false });
    }

    // The owner of the key, with GitHub's no-reply address: otherwise their real one could end up in public.
    private (string Name, string Mail)? _me;
    public async Task<JsonNode> Me()
    {
        if (_me is null)
        {
            var user = await Send(HttpMethod.Get, "/user");
            _me = ((string)user["login"]!, $"{(long)user["id"]!}+{(string)user["login"]!}@users.noreply.github.com");
        }
        return new JsonObject { ["name"] = _me.Value.Name, ["email"] = _me.Value.Mail };
    }

    private async Task<JsonNode> Send(HttpMethod method, string path, JsonNode? body = null)
    {
        using var request = new HttpRequestMessage(method, api + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        request.Headers.UserAgent.ParseAdd("FsCopilotBot");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await http.SendAsync(request);
        if (response.IsSuccessStatusCode) return JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        if (method == HttpMethod.Patch && response.StatusCode is HttpStatusCode.UnprocessableEntity or HttpStatusCode.Conflict) throw new Moved();
        throw new InvalidOperationException(response.StatusCode switch
        {
            HttpStatusCode.Unauthorized => "GitHub doesn't accept the key",
            HttpStatusCode.Forbidden or HttpStatusCode.NotFound => "the GitHub key isn't allowed to do that",
            _ => $"GitHub answered {(int)response.StatusCode}"
        });
    }
}

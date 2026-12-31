namespace FsCopilot.Bot.Tests;

using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;

// Discord and GitHub on this PC: remembers what the bot says and what it commits.
public sealed class Pretend : IDisposable
{
    private static int _port = 18700 + Environment.ProcessId % 400;
    private readonly HttpListener _web = new();
    public readonly string At;
    public readonly Dictionary<string, string> Repo = [];
    public readonly List<string> Branches = ["main", "bot-test2"], Commits = [], Said = [], Order = [];
    public readonly Dictionary<string, JsonObject> Posts = [];
    public readonly Dictionary<string, string> Parents = [], Files = [];
    public readonly List<JsonObject> Heard = [];
    public int MoveAway;
    public bool Refuse;
    // how long every answer takes, like over the internet
    public int Slow;
    public string Fans = "[]", Roles = "[]";
    public JsonArray Active = [];
    public WebSocket? Gateway;
    private int _head = 1, _said = 900;
    private JsonArray? _tree;
    private string _message = "";

    public Pretend()
    {
        At = $"http://127.0.0.1:{Interlocked.Increment(ref _port)}";
        _web.Prefixes.Add(At + "/");
        _web.Start();
        _ = Task.Run(async () =>
        {
            while (_web.IsListening)
            {
                HttpListenerContext c;
                try { c = await _web.GetContextAsync(); } catch (Exception) { return; }
                _ = Task.Run(() => c.Request.IsWebSocketRequest ? Talk(c) : Answer(c));
            }
        });
    }

    // somebody else changes the page
    public void Push(string path, string text) { lock (this) { Repo[path] = text; _head++; } }

    public void Dispose() => _web.Close();

    public JsonObject File(string name, string text, string? title = null)
    {
        var id = (Files.Count + 1).ToString();
        Files[id] = text;
        var file = new JsonObject { ["filename"] = name, ["size"] = Encoding.UTF8.GetByteCount(text), ["url"] = $"{At}/file/{id}" };
        if (title is not null) file["title"] = title;
        return file;
    }

    private async Task Answer(HttpListenerContext c)
    {
        var body = await new StreamReader(c.Request.InputStream, Encoding.UTF8).ReadToEndAsync();
        var json = body.Length > 0 ? JsonNode.Parse(body) : null;
        var path = Uri.UnescapeDataString(c.Request.Url!.AbsolutePath);
        var (status, answer) = (200, "{}");
        if (Slow > 0) await Task.Delay(Slow);
        lock (this)
        {
            var p = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            switch (c.Request.HttpMethod, p)
            {
                case ("GET", ["file", var id]): answer = Files[id]; break;
                case ("GET", ["d", "gateway", "bot"]): answer = $"{{\"url\":\"{At.Replace("http", "ws")}/gw\"}}"; break;
                case ("PUT", ["d", "applications", ..]): Order.Add("commands " + json!.AsArray().Count); break;
                case ("POST", ["d", "interactions", ..]):
                    Order.Add("ack");
                    if (json!["data"]?["content"] is { } quick) Said.Add("(only them) " + (string)quick!);
                    status = 204; answer = ""; break;
                case ("PATCH", ["d", "webhooks", ..]):
                case ("POST", ["d", "channels", _, "messages"]):
                case ("PATCH", ["d", "channels", _, "messages", _]):
                    Order.Add("say"); Said.Add((string)json!["content"]!);
                    answer = $"{{\"id\":\"{(c.Request.HttpMethod == "POST" ? ++_said : _said)}\"}}"; break;
                case ("GET", ["d", "channels", var ch]): answer = $"{{\"id\":\"{ch}\",\"parent_id\":\"{Parents.GetValueOrDefault(ch, "0")}\"}}"; break;
                case ("GET", ["d", "channels", _, "messages", var m]): answer = Posts[m].ToJsonString(); break;
                case ("GET", ["d", "channels", var ch, "messages"]): answer = new JsonArray(Posts.Values.Where(x => (string?)x["channel"] == ch).Select(x => (JsonNode)x.DeepClone()).ToArray()).ToJsonString(); break;
                case ("GET", ["d", "channels", _, "messages", _, "reactions", _]): answer = Fans; break;
                case ("GET", ["d", "guilds", _, "members", _]): answer = $"{{\"roles\":{Roles}}}"; break;
                case ("GET", ["d", "guilds", _, "threads", "active"]): answer = new JsonObject { ["threads"] = Active.DeepClone() }.ToJsonString(); break;
                case ("GET", ["d", "channels", _, "threads", "archived", "public"]): answer = "{\"threads\":[]}"; break;

                case ("GET", ["g", "repos", _, _, "git", "ref", ..]): answer = $"{{\"object\":{{\"sha\":\"c{_head}\"}}}}"; break;
                case ("GET", ["g", "repos", _, _, "git", "commits", var cm]): answer = $"{{\"tree\":{{\"sha\":\"t{cm}\"}}}}"; break;
                case ("GET", ["g", "repos", _, _, "git", "trees", _]):
                    answer = new JsonObject { ["truncated"] = false, ["tree"] = new JsonArray(Repo.Select(f => (JsonNode)new JsonObject { ["path"] = f.Key, ["type"] = "blob", ["sha"] = Convert.ToHexString(Encoding.UTF8.GetBytes(f.Key + "|" + f.Value.GetHashCode())) }).ToArray()) }.ToJsonString(); break;
                case ("GET", ["g", "repos", _, _, "git", "blobs", var b]):
                    var name = Encoding.UTF8.GetString(Convert.FromHexString(b)).Split('|')[0];
                    answer = $"{{\"content\":\"{Convert.ToBase64String(Encoding.UTF8.GetBytes(Repo[name]))}\"}}"; break;
                case ("POST", ["g", "repos", _, _, "git", "trees"]): _tree = json!["tree"]!.AsArray(); answer = "{\"sha\":\"tn\"}"; status = 201; break;
                case ("POST", ["g", "repos", _, _, "git", "commits"]): Assert.Equal("77+me@users.noreply.github.com", (string?)json!["author"]!["email"]); Assert.Equal("77+me@users.noreply.github.com", (string?)json["committer"]!["email"]); _message = (string)json["message"]!; answer = $"{{\"sha\":\"c{_head + 1}\"}}"; status = 201; break;
                case ("PATCH", ["g", "repos", _, _, "git", "refs", ..]):
                    if (Refuse) { status = 403; break; }
                    if (MoveAway-- > 0) { status = 422; break; }
                    Assert.False((bool)json!["force"]!);
                    foreach (var f in _tree!) Repo[(string)f!["path"]!] = (string)f["content"]!;
                    _head++; Commits.Add(_message); Order.Add("commit"); break;
                case ("GET", ["g", "repos", _, _, "git", "matching-refs", "heads", var start]): answer = new JsonArray(Branches.Where(b => b.StartsWith(start)).Select(b => (JsonNode)new JsonObject { ["ref"] = "refs/heads/" + b }).ToArray()).ToJsonString(); break;
                case ("POST", ["g", "repos", _, _, "git", "refs"]): Assert.Equal($"c{_head}", (string?)json!["sha"]); Branches.Add(((string)json["ref"]!)["refs/heads/".Length..]); status = 201; break;
                case ("GET", ["g", "user"]): answer = "{\"login\":\"me\",\"id\":77,\"email\":\"private@example.com\"}"; break;
                case ("GET", ["g", "repos", _, _]): answer = "{\"permissions\":{\"push\":true}}"; break;
                default: status = 404; break;
            }
        }
        c.Response.StatusCode = status;
        if (status != 204) await c.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(answer));
        c.Response.Close();
    }

    private async Task Talk(HttpListenerContext c)
    {
        var socket = (await c.AcceptWebSocketAsync(null)).WebSocket;
        Gateway = socket;
        await Tell(new JsonObject { ["op"] = 10, ["d"] = new JsonObject { ["heartbeat_interval"] = 200 } });
        var part = new byte[8192];
        try
        {
            while (true)
            {
                var got = await socket.ReceiveAsync(part, default);
                if (got.MessageType == WebSocketMessageType.Close) return;
                var said = JsonNode.Parse(part.AsSpan(0, got.Count).ToArray())!.AsObject();
                lock (Heard) Heard.Add(said);
                if ((int)said["op"]! == 1) await Tell(new JsonObject { ["op"] = 11 });
                if ((int)said["op"]! == 2) await Tell(new JsonObject { ["op"] = 0, ["s"] = 1, ["t"] = "READY", ["d"] = new JsonObject { ["session_id"] = "S", ["resume_gateway_url"] = At.Replace("http", "ws") + "/gw" } });
                if ((int)said["op"]! == 6) await Tell(new JsonObject { ["op"] = 0, ["s"] = 9, ["t"] = "RESUMED", ["d"] = new JsonObject() });
            }
        }
        catch (WebSocketException) { }
    }

    public Task Tell(JsonObject what) => Gateway!.SendAsync(Encoding.UTF8.GetBytes(what.ToJsonString()), WebSocketMessageType.Text, true, default);
}

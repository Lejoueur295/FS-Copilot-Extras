namespace FsCopilot.Bot;

using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;

/// <summary>The few things the bot needs from Discord: its requests and its live connection.</summary>
public sealed class Discord(HttpClient http, string key, Action<string> log, string api = "https://discord.com/api/v10")
{
    // servers, reactions, and what is in messages (without that one a post's files stay hidden)
    private const int Intents = 1 << 0 | 1 << 10 | 1 << 15;

    private string? _session, _resume;
    private int? _last;

    // ---- requests ----

    public async Task<JsonNode?> Send(HttpMethod method, string path, JsonNode? body = null, bool signed = true)
    {
        for (var attempt = 1; ; attempt++)
        {
            using var request = new HttpRequestMessage(method, api + path);
            if (signed) request.Headers.Authorization = new AuthenticationHeaderValue("Bot", key);
            request.Headers.TryAddWithoutValidation("User-Agent", "DiscordBot (https://discord.com, 1.0)");
            if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            using var response = await http.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            if (response.IsSuccessStatusCode) return text.Length > 0 ? JsonNode.Parse(text) : null;
            if (attempt < 5 && response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(60, (response.Headers.RetryAfter?.Delta?.TotalSeconds ?? 1) + 0.2)));
                continue;
            }
            if (attempt < 4 && (int)response.StatusCode >= 500) { await Task.Delay(1000 * attempt); continue; }
            throw new DiscordRefused(response.StatusCode, $"Discord answered {(int)response.StatusCode} to {method} {path.Split("/webhooks/")[0]}");
        }
    }

    public async Task<byte[]> Download(string url, int most)
    {
        var from = new Uri(url);
        if (!from.IsLoopback && (from.Scheme != "https" || from.Host is not ("cdn.discordapp.com" or "media.discordapp.net")))
            throw new InvalidOperationException("that file isn't on Discord");
        using var response = await http.GetAsync(from, HttpCompletionOption.ResponseHeadersRead);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync();
        using var file = new MemoryStream();
        var part = new byte[16384];
        for (int n; (n = await stream.ReadAsync(part)) > 0;)
        {
            file.Write(part, 0, n);
            if (file.Length > most) throw new InvalidOperationException("the file is too big");
        }
        return file.ToArray();
    }

    // ---- live connection ----

    /// <summary>Stays connected until stopped, and picks up where it was after a cut.</summary>
    public async Task Listen(Action<string, JsonNode> happened, CancellationToken ct)
    {
        var wait = 1;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var url = _resume ?? (string)(await Send(HttpMethod.Get, "/gateway/bot"))!["url"]!;
                if (await Connection(url, happened, ct)) wait = 1;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (DiscordRefused e) when (e.Status == HttpStatusCode.Unauthorized) { throw new InvalidOperationException("Discord doesn't accept the key in keys.txt"); }
            catch (Exception e) when (e is not InvalidOperationException { Source: Fatal }) { log($"Connection to Discord lost: {e.Message}"); _resume = null; }
            try { await Task.Delay(TimeSpan.FromSeconds(wait), ct); } catch (OperationCanceledException) { return; }
            wait = Math.Min(60, wait * 2);
        }
    }

    private const string Fatal = "fatal";

    private async Task<bool> Connection(string url, Action<string, JsonNode> happened, CancellationToken ct)
    {
        using var socket = new ClientWebSocket();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await socket.ConnectAsync(new Uri(url.TrimEnd('/') + "/?v=10&encoding=json"), ct);
        var writing = new SemaphoreSlim(1);
        var answered = true;
        var ready = false;
        Task? beat = null;

        async Task Say(int op, JsonNode? d)
        {
            var bytes = Encoding.UTF8.GetBytes(new JsonObject { ["op"] = op, ["d"] = d }.ToJsonString());
            await writing.WaitAsync(stop.Token);
            try { await socket.SendAsync(bytes, WebSocketMessageType.Text, true, stop.Token); }
            finally { writing.Release(); }
        }

        async Task Beat(int every)
        {
            try
            {
                await Task.Delay((int)(every * Random.Shared.NextDouble()), stop.Token);
                while (true)
                {
                    if (!answered) { socket.Abort(); return; }
                    answered = false;
                    await Say(1, _last);
                    await Task.Delay(every, stop.Token);
                }
            }
            catch (Exception) { socket.Abort(); }
        }

        try
        {
            while (await Receive(socket, stop.Token) is { } message)
            {
                if (message["s"] is { } s) _last = (int)s;
                switch ((int)message["op"]!)
                {
                    case 10:
                        beat = Beat((int)message["d"]!["heartbeat_interval"]!);
                        await (_session is not null
                            ? Say(6, new JsonObject { ["token"] = key, ["session_id"] = _session, ["seq"] = _last })
                            : Say(2, new JsonObject
                            {
                                ["token"] = key, ["intents"] = Intents,
                                ["properties"] = new JsonObject { ["os"] = "windows", ["browser"] = "fsc", ["device"] = "fsc" }
                            }));
                        break;
                    case 11: answered = true; break;
                    case 1: await Say(1, _last); break;
                    case 7: return ready;
                    case 9:
                        if (message["d"]?.GetValue<bool>() != true) (_session, _resume, _last) = (null, null, null);
                        await Task.Delay(Random.Shared.Next(1000, 3000), stop.Token);
                        return ready;
                    case 0:
                        var what = (string)message["t"]!;
                        if (what == "READY") (_session, _resume) = ((string)message["d"]!["session_id"]!, (string?)message["d"]!["resume_gateway_url"]);
                        if (what is "READY" or "RESUMED") ready = true;
                        try { happened(what, message["d"]!); }
                        catch (Exception e) { log($"{what}: {e.Message}"); }
                        break;
                }
            }
            switch ((int?)socket.CloseStatus)
            {
                case 4004: throw new InvalidOperationException("Discord doesn't accept the key in keys.txt") { Source = Fatal };
                case 4013 or 4014:
                    throw new InvalidOperationException("turn on \"Message Content Intent\" for the bot, on the Bot page of discord.com/developers") { Source = Fatal };
                case 4007 or 4009: (_session, _resume, _last) = (null, null, null); break;
            }
            return ready;
        }
        finally
        {
            stop.Cancel();
            if (beat is not null) await beat;
        }
    }

    private static async Task<JsonNode?> Receive(ClientWebSocket socket, CancellationToken ct)
    {
        using var message = new MemoryStream();
        var part = new byte[16384];
        while (true)
        {
            var got = await socket.ReceiveAsync(part, ct);
            if (got.MessageType == WebSocketMessageType.Close) return null;
            message.Write(part, 0, got.Count);
            if (got.EndOfMessage) return JsonNode.Parse(message.ToArray());
        }
    }
}

public sealed class DiscordRefused(HttpStatusCode status, string message) : Exception(message)
{
    public HttpStatusCode Status => status;
}

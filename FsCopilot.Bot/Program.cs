using System.Text;
using FsCopilot.Bot;

Console.OutputEncoding = Encoding.UTF8;
var folder = AppContext.BaseDirectory;
var logFile = Path.Combine(folder, "bot.log");
var writing = new object();
void Log(string line)
{
    line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {line}";
    lock (writing)
    {
        Console.WriteLine(line);
        try { File.AppendAllText(logFile, line + Environment.NewLine); } catch (IOException) { }
    }
}

int Stop(string why)
{
    Log("Stopped: " + why);
    if (!Console.IsInputRedirected) { Console.WriteLine("Press Enter to close."); Console.ReadLine(); }
    return 1;
}

// "FsCopilotBot check folder": only says which files the bot would refuse
if (args is ["check", var checking])
{
    var files = Directory.GetFiles(checking, "*.yaml", SearchOption.AllDirectories);
    var bad = files.Select(f => ProfileFile.Read(Path.GetFileNameWithoutExtension(f), File.ReadAllBytes(f))).Where(f => f.Problem is not null).ToArray();
    foreach (var f in bad) Console.WriteLine($"{f.Name}: {f.Problem}");
    Console.WriteLine($"{files.Length} files, {bad.Length} would be refused");
    return bad.Length > 0 ? 1 : 0;
}

using var once = new Mutex(true, "FsCopilotBot", out var first);
if (!first) return Stop("the bot is already running");

var keyFile = Path.Combine(folder, "keys.txt");
var keys = Keys.Read(keyFile);
if (!File.Exists(keyFile) && keys.Discord.Length == 0) File.WriteAllLines(keyFile, ["# Never share this file or put it on GitHub.", "discord=", "github="]);
if (keys.Discord.Length == 0 || keys.GitHub.Length == 0) return Stop("put the Discord and the GitHub key in keys.txt first, see README.txt");

var settingsFile = Path.Combine(folder, "settings.yaml");
Settings? last = null;
Settings Read()
{
    try { return last = Settings.Parse(File.ReadAllText(settingsFile)); }
    catch (Exception e) when (last is not null) { Log($"settings.yaml can't be read, the last good one stays: {e.Message}"); return last; }
}

// connections stay open, a new one costs a tenth of a second each time
using var http = new HttpClient(new SocketsHttpHandler { PooledConnectionIdleTimeout = TimeSpan.FromMinutes(20) }) { Timeout = TimeSpan.FromSeconds(30) };
using var end = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; end.Cancel(); };
try
{
    var set = Read();
    var page = new GitHubPage(http, keys.GitHub);
    if (!await page.CanWrite(set.Repository)) return Stop($"the GitHub key can't write to {set.Repository}, it needs \"Contents: Read and write\"");
    if (await page.MakeBranch(set.Repository, set.Branch)) Log($"Made the branch {set.Branch} on GitHub");
    Log($"GitHub: {set.Repository}, {(set.Branch == "main" ? "main: what is published goes to every pilot" : $"branch {set.Branch}: only a test, no pilot gets this")}");
    if (set.PublishBy is not { Length: > 0 }) Log("publish_by is empty in settings.yaml: nobody can publish");
    if (set.RocketBy is not { Length: > 0 }) Log("rocket_by is empty in settings.yaml: no 🚀 counts");

    var discord = new Discord(http, keys.Discord, Log);
    var publisher = new Publisher(discord, page, Read, Path.Combine(folder, "done.txt"), Log);
    async void Happened(string what, System.Text.Json.Nodes.JsonNode d)
    {
        try { await publisher.Happened(what, d); }
        catch (Exception e) { Log($"{what}: {e.Message}"); }
    }
    await discord.Listen(Happened, end.Token);
    Log("Stopped");
    return 0;
}
catch (Exception e) { return Stop(e.Message); }

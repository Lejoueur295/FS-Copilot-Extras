namespace FsCopilot.Bot;

using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

public sealed class Settings
{
    public string Server { get; set; } = "";
    public string CommandChannel { get; set; } = "";
    public string RocketChannel { get; set; } = "";
    public string[]? PublishBy { get; set; } = [];
    public string[]? RocketBy { get; set; } = [];
    public string Repository { get; set; } = "";
    public string Branch { get; set; } = "main";
    public string[]? Keep { get; set; } = [];

    public static Settings Parse(string yaml)
    {
        var set = new DeserializerBuilder().WithNamingConvention(UnderscoredNamingConvention.Instance).Build().Deserialize<Settings?>(yaml) ?? new();
        set.CommandChannel = Id(set.CommandChannel);
        set.RocketChannel = Id(set.RocketChannel);
        return set;
    }

    // a copied link is fine too: .../channels/server/channel
    private static string Id(string? channel) => (channel ?? "").Trim().TrimEnd('/').Split('/')[^1];

    public static bool Listed(string[]? list, string user, IEnumerable<string> roles) =>
        list is { Length: > 0 } && (list.Contains("everyone", StringComparer.OrdinalIgnoreCase) || list.Contains(user) || roles.Any(list.Contains));
}

// The two secrets, from keys.txt or from the environment on a server.
public sealed record Keys(string Discord, string GitHub)
{
    public static Keys Read(string file)
    {
        var lines = File.Exists(file) ? File.ReadAllLines(file) : [];
        string Find(string name, string variable) =>
            Environment.GetEnvironmentVariable(variable) is { Length: > 0 } set ? set.Trim()
                : lines.Select(l => l.Trim()).Where(l => l.StartsWith(name + "=", StringComparison.OrdinalIgnoreCase))
                    .Select(l => l[(name.Length + 1)..].Trim()).FirstOrDefault() ?? "";
        return new(Find("discord", "FSC_DISCORD_TOKEN"), Find("github", "FSC_GITHUB_TOKEN"));
    }

    // never shown by accident
    public override string ToString() => "Keys";
}

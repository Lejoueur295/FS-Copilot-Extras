namespace FsCopilot.Tests;

using System.Reflection;
using System.Text.RegularExpressions;
using YamlDotNet.Serialization;

public class BotWordsTests
{
    // The bot refuses words the app doesn't know, so it has to know all of them.
    [Fact]
    public void The_bot_knows_the_same_words_as_the_app()
    {
        var config = typeof(Simulation.Definitions).GetNestedType("Config", BindingFlags.NonPublic)!;
        string[] Words(Type type) => type.GetProperties().Select(p => p.GetCustomAttribute<YamlMemberAttribute>()!.Alias!).Order().ToArray();
        Assert.Equal(Words(config), Bot.ProfileFile.TopWords.Order());
        Assert.Equal(Words(config.GetNestedType("Link")!), Bot.ProfileFile.LineWords.Order());
    }

    // A set: whose get: was taken out counts for the line above it, and presses the wrong button.
    [Theory]
    [InlineData("A350")]
    [InlineData("FNX_32X")]
    [InlineData("inibuilds-a340")]
    [InlineData("inibuilds-a380")]
    [InlineData("microsoft-aircraft-c17")]
    [InlineData("microsoft_pc12_ngx")]
    [InlineData("microsoft_pc24")]
    [InlineData("PMDG 777-200ER")]
    [InlineData("PMDG 777-200LR")]
    [InlineData("PMDG 777-300ER")]
    [InlineData("PMDG 777F")]
    [InlineData("synaptic_a220")]
    public void Our_profiles_have_no_leftover_lines(string name)
    {
        var folder = AppContext.BaseDirectory;
        while (!Directory.Exists(Path.Combine(folder, "FsCopilot.Bot"))) folder = Path.GetDirectoryName(folder)!;
        var words = new HashSet<string>();
        var number = 0;
        foreach (var line in File.ReadLines(Path.Combine(folder, "Definitions", name + ".yaml")))
        {
            number++;
            if (Regex.Match(line, @"^\s+(- )?([a-z]+):") is not { Success: true } m) continue;
            if (m.Groups[1].Success) words.Clear();
            Assert.True(words.Add(m.Groups[2].Value), $"{name} line {number}: '{m.Groups[2].Value}:' again");
        }
    }
}

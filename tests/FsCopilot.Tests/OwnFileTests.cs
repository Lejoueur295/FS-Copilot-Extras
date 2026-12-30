using FenixSync;

namespace FsCopilot.Tests;

public sealed class OwnFileTests : IDisposable
{
    readonly string _dir = Directory.CreateTempSubdirectory("fsc-own").FullName; readonly List<string> _log = [];
    public void Dispose() => Directory.Delete(_dir, true);
    string At(string n) => Path.Combine(_dir, n);
    const string File1 = "{\r\n  \"secret_token\": \"a\\u002Bb/c\",\r\n  \"efis_baro_linking_type\": \"Independent\",\r\n  \"fd_ls_sync_enabled\": \"true\",\r\n  \"gpws500\": \"false\",\r\n  \"baro_unit\": \"Hpa\"\r\n}";
    static readonly Dictionary<string, Mine> Borrowed = new()
    {
        ["efis_baro_linking_type"] = new("LinkedWithStandby", "UserFile", "Independent"), ["fd_ls_sync_enabled"] = new("False", "UserFile", "True"), ["gpws500"] = new("True", "Internal", "False"),
    };

    [Fact] public void OwnValuesComeBackAndNothingElseChanges()
    {
        File.WriteAllText(At("s.json"), File1); Assert.True(OwnFile.PutBack(At("s.json"), Borrowed, _log.Add));
        Assert.Equal(File1.Replace("Independent", "LinkedWithStandby").Replace("\"true\"", "\"false\"").Replace("  \"gpws500\": \"false\",\r\n", ""), File.ReadAllText(At("s.json")));
        Assert.Single(Directory.GetFiles(_dir)); Assert.DoesNotContain(_log, l => l.Contains("b/c"));
    }
    [Fact] public void WhatThePilotChangedSinceIsKept()
    {
        File.WriteAllText(At("s.json"), File1.Replace("Independent", "Linked")); OwnFile.PutBack(At("s.json"), Borrowed, _log.Add);
        Assert.Contains("\"efis_baro_linking_type\": \"Linked\"", File.ReadAllText(At("s.json")));
    }
    [Theory] [InlineData("")] [InlineData("[1]")] [InlineData("{ \"a\": ")]
    public void AnUnknownFileIsLeftAlone(string text)
    {
        File.WriteAllText(At("s.json"), text); Assert.False(OwnFile.PutBack(At("s.json"), Borrowed, _log.Add)); Assert.Equal(text, File.ReadAllText(At("s.json")));
        Assert.False(OwnFile.PutBack(At("none.json"), Borrowed, _log.Add));
    }
    sealed class Closed : ISettings { public void Set(string k, string v) => throw new Exception("Fenix is closed"); public void Default(string k) => throw new Exception("Fenix is closed"); }
    [Fact] public void TheCopyIsDroppedOnlyWhenTheFileIsRight()
    {
        var own = new OwnCopy(At("place"), At("old.json")); own.Save(System.Text.Json.JsonSerializer.Serialize(Borrowed));
        Options New() => new(new Closed(), own.Load, own.Save, () => "", (_, _) => { }, _log.Add, () => 0, "x");
        New().EndInFile(At("s.json")); Assert.NotNull(own.Load());   // no file: keep the copy
        File.WriteAllText(At("s.json"), File1); var o = New(); Assert.True(o.Borrowed); o.EndInFile(At("s.json")); Assert.False(o.Borrowed); Assert.Null(own.Load());
        Assert.Contains("LinkedWithStandby", File.ReadAllText(At("s.json")));
    }
    [Fact] public void TheCopyOfAnOlderVersionIsTakenOver()
    {
        File.WriteAllText(At("old.json"), "{}x"); var own = new OwnCopy(At("place"), At("old.json")); Assert.Equal("{}x", own.Load());
        own.Save("new"); Assert.Equal("new", own.Load()); Assert.False(File.Exists(At("old.json"))); own.Save(""); Assert.Null(own.Load());
    }
}

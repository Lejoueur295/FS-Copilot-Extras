using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using FsCopilot.Connection;
using FsCopilot.Network;
using FsCopilot.Simulation;
using Xunit;

namespace FsCopilot.Tests;

public sealed class InstallerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "fsc-installer-" + Guid.NewGuid().ToString("N"));

    public void Dispose() { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); }

    private static string Shipped(string folder, [System.Runtime.CompilerServices.CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "FsCopilot.Bridge", folder));
    private static string Bridge => Path.Combine(Shipped("Packages"), "fscopilot-bridge");

    private string Write(string path, string text)
    {
        var file = Path.Combine(_dir, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text);
        return file;
    }

    // A UserCfg.opt as the sims write it, with its packages folder there or not.
    private string Config(string name, string packages, bool there = true)
    {
        if (there) Directory.CreateDirectory(packages);
        return Write(name, $"Version 66\r\n{{Video\r\n}}\r\nInstalledPackagesPath \"{packages}\"\r\n");
    }

    private string At(string name) => Path.Combine(_dir, name);

    [Fact]
    public void Finds_each_simulator_that_is_there()
    {
        var sims = Installer.Find([
            ("24 Store", false, Config("a.opt", At("p24"))),
            ("24 Steam", false, At("not-there.opt")),
            ("20 Steam", true, Config("b.opt", At("p20")))]);
        Assert.Equal([("24 Store", false, At(@"p24\Community")), ("20 Steam", true, At(@"p20\Community"))],
            sims.Select(s => (s.Name, s.Is2020, s.Community)));
    }

    [Fact]
    public void A_removed_simulator_does_not_stop_the_other_one()
    {
        var sims = Installer.Find([
            ("gone", true, Config("a.opt", At("gone"), there: false)),
            ("drive", true, Write("b.opt", "InstalledPackagesPath \"Q:\\nowhere\\Packages\"\r\n")),
            ("broken", true, Write("c.opt", "InstalledPackagesPath \"C:\\a\0b\"\r\n")),
            ("empty", true, Write("d.opt", "")),
            ("24", false, Config("e.opt", At("p24")))]);
        Assert.Equal("24", Assert.Single(sims).Name);
        Installer.Deploy(sims, Bridge, Shipped("MSFS2020"));
        Assert.False(Installer.Outdated(sims[0], Bridge, Shipped("MSFS2020")));
    }

    [Fact]
    public void One_folder_for_both_gets_the_2024_bridge()
    {
        var sims = Installer.Find([("24", false, Config("a.opt", At("p"))), ("20", true, Config("b.opt", At("p") + "\\"))]);
        Assert.False(Assert.Single(sims).Is2020);
    }

    [Fact]
    public void Each_simulator_gets_its_own_module()
    {
        var sims = Installer.Find([("24", false, Config("a.opt", At("p24"))), ("20", true, Config("b.opt", At("p20")))]);
        Assert.All(sims, s => Assert.True(Installer.Outdated(s, Bridge, Shipped("MSFS2020"))));
        Installer.Deploy(sims, Bridge, Shipped("MSFS2020"));
        Assert.All(sims, s => Assert.False(Installer.Outdated(s, Bridge, Shipped("MSFS2020"))));

        byte[] Module(Installer.Sim s) => File.ReadAllBytes(Path.Combine(s.Community, "fscopilot-bridge", "modules", "FsCopilot.wasm"));
        Assert.Equal(File.ReadAllBytes(Path.Combine(Bridge, "modules", "FsCopilot.wasm")), Module(sims[0]));
        Assert.Equal(File.ReadAllBytes(Path.Combine(Shipped("MSFS2020"), "modules", "FsCopilot.wasm")), Module(sims[1]));
        Assert.NotEqual(Module(sims[0]), Module(sims[1]));

        // The 2024 bridge that every version up to 1.5.2 put in 2020 is replaced, and only there.
        File.Copy(Path.Combine(Bridge, "modules", "FsCopilot.wasm"), Path.Combine(sims[1].Community, "fscopilot-bridge", "modules", "FsCopilot.wasm"), true);
        Assert.False(Installer.Outdated(sims[0], Bridge, Shipped("MSFS2020")));
        Assert.True(Installer.Outdated(sims[1], Bridge, Shipped("MSFS2020")));
    }

    // The simulator doesn't load a package whose files have other sizes than layout.json says.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_layout_has_the_right_sizes(bool is2020)
    {
        var files = Installer.BridgeFiles(Bridge, Shipped("MSFS2020"), is2020);
        using var layout = JsonDocument.Parse(File.ReadAllText(files["layout.json"]));
        var listed = layout.RootElement.GetProperty("content").EnumerateArray()
            .ToDictionary(e => e.GetProperty("path").GetString()!, e => e.GetProperty("size").GetInt64());
        Assert.Equal(files.Keys.Where(f => f is not ("layout.json" or "manifest.json")).Order(), listed.Keys.Order());
        Assert.All(listed, f => Assert.Equal(f.Value, new FileInfo(files[f.Key]).Length));
    }

    [Fact]
    public void A_failure_is_told_and_the_other_simulator_still_gets_its_bridge()
    {
        var sims = Installer.Find([("24", false, Config("a.opt", At("p24"))), ("20", true, Config("b.opt", At("p20")))]);
        var held = Write(@"p24\Community\fscopilot-bridge\modules\FsCopilot.wasm", "old");
        using (File.Open(held, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var e = Assert.Throws<IOException>(() => Installer.Deploy(sims, Bridge, Shipped("MSFS2020")));
            Assert.StartsWith("24:", e.Message);
        }
        Assert.False(Installer.Outdated(sims[1], Bridge, Shipped("MSFS2020")));
        Installer.Deploy(sims, Bridge, Shipped("MSFS2020"));
        Assert.False(Installer.Outdated(sims[0], Bridge, Shipped("MSFS2020")));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("{\"type\":\"interact\",\"value\":\"cut o")]
    [InlineData("\0\0")]
    public void A_bridge_message_that_cannot_be_read_is_left_out(string? json) =>
        Assert.NotEqual(JsonValueKind.Object, SimClient.ReadMessage(json).ValueKind);

    [Fact]
    public void A_number_that_is_null_is_no_exception()
    {
        var m = SimClient.ReadMessage("{\"type\":\"screen\",\"x\":null,\"w\":3}");
        Assert.Equal((0, 3), (m.Double("x"), m.Double("w")));
    }

    [Fact]
    public void A_peer_id_is_taken_only_when_it_goes_on()
    {
        var now = DateTime.UtcNow;
        Assert.False(RelayNetwork.StaysTaken(null, now));
        Assert.False(RelayNetwork.StaysTaken(now.AddSeconds(-15), now));
        Assert.True(RelayNetwork.StaysTaken(now.AddSeconds(-26), now));
    }

    // The Fenix sidesticks: the other pilot's FS Copilot started again and counts from 1.
    [Theory]
    [InlineData(10u, 10u, true)]
    [InlineData(9u, 10u, true)]
    [InlineData(11u, 10u, false)]
    [InlineData(1u, 0u, false)]
    [InlineData(1u, 14400u, false)]
    [InlineData(14000u, 14400u, true)]
    public void A_restart_of_the_other_pilot_is_no_late_packet(uint sequence, uint newest, bool late) =>
        Assert.Equal(late, FenixSidestickCoordinator.IsLate(sequence, newest, 5000));

    [Fact]
    public void A_profile_that_includes_itself_still_loads()
    {
        var a = "zz-self-" + Guid.NewGuid().ToString("N");
        var file = Path.Combine(AppContext.BaseDirectory, "Definitions", a + ".yaml");
        File.WriteAllText(file, $"include:\n  - {a}.yaml\nshared:\n  - get: L:ONE\n");
        try { Assert.Equal("L:ONE", Assert.Single(Definitions.Load(a)).Get); }
        finally { File.Delete(file); }
    }

}

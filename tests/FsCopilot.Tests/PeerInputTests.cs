namespace FsCopilot.Tests;

using System.Text;
using FsCopilot.Connection;
using FsCopilot.Simulation;

[Collection("Definitions folder")]
public class PeerInputTests
{
    [Theory]
    [InlineData("/acars/system/connect.html?type=ping")]
    [InlineData("/metar?icao=EGLL")]
    public void A_path_stays_on_this_PC(string path) =>
        Assert.Equal($"https://127.0.0.1:{CpdlcSync.Port}{path}", CpdlcSync.LocalUri(path)?.AbsoluteUri);

    [Theory]
    [InlineData("@example.com/x")]
    [InlineData(".example.com/x")]
    [InlineData("0/x")]
    [InlineData("")]
    public void Anything_else_is_refused(string path) => Assert.Null(CpdlcSync.LocalUri(path));

    [Theory]
    [InlineData("https://example.com", true)]
    [InlineData("http://localhost", true)]
    [InlineData("null", true)]
    [InlineData("coui://html_ui", false)]
    [InlineData("", false)]
    public void Web_pages_are_told_apart(string origin, bool web) => Assert.Equal(web, PanelServer.FromWeb(origin));

    [Theory]
    [InlineData("<html>not a profile</html>")]
    [InlineData("shared: [")]
    [InlineData("")]
    public void A_bad_download_leaves_the_profile_alone(string download)
    {
        var name = $"zz_test_save_{Guid.NewGuid():N}";
        var file = Path.Combine(Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "Definitions")).FullName, name + ".yaml");
        const string good = "shared:\n  - get: L:A\n";
        try
        {
            Assert.Single(Definitions.Save(name, Encoding.UTF8.GetBytes(good))!);
            Assert.Null(Definitions.Save(name, Encoding.UTF8.GetBytes(download)));
            Assert.Equal(good, File.ReadAllText(file));
        }
        finally { File.Delete(file); File.Delete(file + ".new"); }
    }
}

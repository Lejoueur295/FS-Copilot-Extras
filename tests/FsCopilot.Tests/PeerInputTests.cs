namespace FsCopilot.Tests;

using System.Text;
using FsCopilot.Connection;
using FsCopilot.Simulation;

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
}

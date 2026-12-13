using Riparr.Core.Agents;

namespace Riparr.Tests;

public sealed class AgentVersionsTests
{
    [Theory]
    [InlineData("0.1.3", "0.1.4", true)]
    [InlineData("0.1.4", "0.1.4", false)]
    [InlineData("0.1.5", "0.1.4", false)]
    [InlineData("0.9.0", "0.10.0", true)]
    [InlineData("v0.1.3", "0.1.4", true)]
    [InlineData("0.1.3+abc123", "0.1.4+def456", true)]
    [InlineData("0.1.4", "0.1.4+def456", false)]
    [InlineData("1.0", "1.0.1", true)]
    // A pre-release is older than its release, and pre-releases order by their label.
    [InlineData("1.2.0-beta", "1.2.0", true)]
    [InlineData("1.2.0", "1.2.0-beta", false)]
    [InlineData("1.2.0-alpha", "1.2.0-beta", true)]
    // Anything that isn't a version (a test or dev agent, a server too old to say) is never outdated.
    [InlineData("test", "0.1.4", false)]
    [InlineData("0.1.3", null, false)]
    [InlineData(null, "0.1.4", false)]
    [InlineData("", "0.1.4", false)]
    public void Outdated_compares_release_versions(string? agent, string? server, bool outdated) =>
        Assert.Equal(outdated, AgentVersions.IsOutdated(agent, server));

    [Theory]
    [InlineData("0.1.4")]
    [InlineData("v0.1.4")]
    [InlineData("0.1.4+abc123")]
    public void The_download_is_the_releases_agent_exe(string version) =>
        Assert.Equal("https://github.com/rukas/riparr/releases/download/v0.1.4/RiparrAgent.exe", AgentVersions.DownloadUrl(version));
}

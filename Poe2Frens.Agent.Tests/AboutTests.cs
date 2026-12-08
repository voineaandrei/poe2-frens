using Poe2Frens.Agent;

namespace Poe2Frens.Agent.Tests;

/// <summary>The About box shows the git commit the build came from, read from the informational version.</summary>
public sealed class AboutTests
{
    [Theory]
    [InlineData("0.5.1+2349a5f117cad113b4879428ab5d3eb6d2bcae03", "2349a5f117cad113b4879428ab5d3eb6d2bcae03")]
    [InlineData("0.5.1+2349A5F", "2349a5f")]
    [InlineData("0.5.1", null)]
    [InlineData("0.5.1+local", null)]
    [InlineData(null, null)]
    public void The_commit_comes_from_the_informational_version(string? version, string? commit) =>
        Assert.Equal(commit, About.CommitOf(version));

    [Fact]
    public void A_test_build_knows_its_commit_or_says_unknown()
    {
        var text = About.Text(new Settings(), ["Synced", "Drop filter: off"]);
        Assert.Contains("PoE2 Frens agent v", text);
        Assert.Contains("Commit: ", text);
        Assert.Contains("Drop filter: off", text);
    }
}

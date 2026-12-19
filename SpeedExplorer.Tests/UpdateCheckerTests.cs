using Xunit;

namespace SpeedExplorer.Tests;

/// <summary>
/// The update checker compares the running version against the latest GitHub release tag.
/// These cover the version-comparison core (the network call itself is silent-fail by design).
/// </summary>
public class UpdateCheckerTests
{
    [Theory]
    [InlineData("v0.4.0", "0.3.0", true)]
    [InlineData("v0.3.0", "0.3.0", false)]      // equal is not "newer"
    [InlineData("v0.2.0", "0.3.0", false)]      // older release (current real-world state)
    [InlineData("v1.0.0", "0.9.9", true)]
    [InlineData("v0.3.1", "0.3.0", true)]
    [InlineData("v0.10.0", "0.9.0", true)]      // numeric, not lexicographic
    [InlineData("0.4.0", "0.3.0", true)]        // tag without leading "v"
    [InlineData("v1.2", "1.2.0", false)]        // fewer components is not newer
    [InlineData("v2.0.0-beta", "1.9.0", true)]  // prerelease stripped, compares as 2.0.0
    [InlineData("garbage", "0.3.0", false)]
    [InlineData("", "0.3.0", false)]
    [InlineData(null, "0.3.0", false)]
    public void IsNewer_compares_release_tags(string? latest, string current, bool expected)
    {
        Assert.Equal(expected, UpdateChecker.IsNewer(latest, current));
    }

    [Fact]
    public void GetCurrentVersion_returns_a_clean_parseable_version()
    {
        string version = UpdateChecker.GetCurrentVersion();

        Assert.False(string.IsNullOrWhiteSpace(version));
        Assert.DoesNotContain("+", version);          // SourceLink "+commit" suffix stripped
        Assert.Matches(@"^\d+(\.\d+)*(-dev)?$", version); // numeric version with optional development suffix
    }
}
using AgentStudio.TeamMembers;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5258: a pin version must lie inside the role's declared range.</summary>
public sealed class SkillVersionRangeTests
{
    [Theory]
    [InlineData("^1.0.0", "1.0.0", true)]
    [InlineData("^1.0.0", "1.9.3", true)]
    [InlineData("^1.0.0", "2.0.0", false)]
    [InlineData("^1.0.0", "0.9.9", false)]
    [InlineData("^1.0.0", "1.1.0-beta", false)]
    [InlineData("^1.0.0-alpha", "1.0.0-beta", true)]
    [InlineData("^1.0.0", "1.0.0+build.7", true)]
    [InlineData("^0.2.3", "0.2.9", true)]
    [InlineData("^0.2.3", "0.3.0", false)]
    [InlineData("^0.0.3", "0.0.4", false)]
    [InlineData("^1.x", "1.4.0", true)]
    [InlineData("~1.2.3", "1.2.9", true)]
    [InlineData("~1.2.3", "1.3.0", false)]
    [InlineData("~ 1", "1.9.0", true)]
    [InlineData("1.2.x", "1.2.7", true)]
    [InlineData("1.2", "1.3.0", false)]
    [InlineData("*", "4.0.0", true)]
    [InlineData("*", "4.0.0-rc.1", false)]
    [InlineData("=1.0.0", "1.0.0", true)]
    [InlineData("1.0.0", "1.0.1", false)]
    [InlineData(">=1.2 <2", "1.2.0", true)]
    [InlineData(">=1.2 <2", "2.0.0", false)]
    [InlineData(">1.2", "1.2.9", false)]
    [InlineData(">1.2", "1.3.0", true)]
    [InlineData("<=1.2", "1.2.9", true)]
    [InlineData("<1.2", "1.1.9", true)]
    [InlineData("<1.2", "1.2.0-rc.1", false)]
    [InlineData("1.0.0 - 2.0.0", "2.0.0", true)]
    [InlineData("1.0.0 - 2", "2.9.0", true)]
    [InlineData("1.0.0 - 2", "3.0.0", false)]
    [InlineData("^1.0.0 || ^3.0.0", "3.1.0", true)]
    [InlineData("^1.0.0 || ^3.0.0", "2.1.0", false)]
    [InlineData("1.0.0-alpha.10", "1.0.0-alpha.10", true)]
    [InlineData(">1.0.0-alpha.2", "1.0.0-alpha.10", true)]
    [InlineData(">1.0.0-alpha.beta", "1.0.0-alpha.10", false)]
    public void Range_contains_the_version_by_npm_semver_rules(string range, string version, bool expected) =>
        Assert.Equal(expected, SkillVersionRange.Satisfies(range, version));

    [Theory]
    [InlineData("^1.0.0", "1.0")]
    [InlineData("^1.0.0", "01.0.0")]
    [InlineData("not a range", "1.0.0")]
    [InlineData(null, "1.0.0")]
    [InlineData("^1.0.0", null)]
    public void Malformed_range_or_version_is_outside(string? range, string? version) =>
        Assert.False(SkillVersionRange.Satisfies(range, version));
}

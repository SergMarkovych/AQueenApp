namespace A27_SemverCompare.Tests;

public class VersionComparerTests
{
    [Fact]
    public void PrereleaseVersionRanksBelowItsReleaseCounterpart()
    {
        var beta = SemVersion.Parse("1.2.0-beta");
        var release = SemVersion.Parse("1.2.0");

        var sign = Math.Sign(VersionComparer.Compare(beta, release));

        Assert.Equal(-1, sign);
    }
}

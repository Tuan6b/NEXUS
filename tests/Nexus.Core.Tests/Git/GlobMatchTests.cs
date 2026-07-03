using Nexus.Core.Git;

namespace Nexus.Core.Tests.Git;

public sealed class GlobMatchTests
{
    [Theory]
    [InlineData("src/auth/**", "src/auth/IAuthService.java")]
    [InlineData("src/auth/**", "src/auth/nested/Deep.java")]
    public void Matches_FileInsideOwnedDirectory_ReturnsTrue(string pattern, string filePath)
    {
        Assert.True(GlobMatch.Matches(pattern, filePath));
    }

    [Theory]
    [InlineData("src/auth/**", "src/authentication/Evil.java")]
    [InlineData("src/auth/**", "src/auth-backup/Evil.java")]
    [InlineData("src/auth/**", "src/authx")]
    public void Matches_SiblingWithSharedPrefix_ReturnsFalse(string pattern, string filePath)
    {
        // Regression: a plain StartsWith("src/auth") would wrongly accept these — they share
        // a string prefix but are NOT inside the "src/auth/" directory.
        Assert.False(GlobMatch.Matches(pattern, filePath));
    }

    [Fact]
    public void Matches_CaseDifference_ReturnsFalse()
    {
        // git/POSIX path matching is case-sensitive; OrdinalIgnoreCase would incorrectly
        // treat "SRC/AUTH/X.java" as inside "src/auth/**".
        Assert.False(GlobMatch.Matches("src/auth/**", "SRC/AUTH/X.java"));
    }

    [Fact]
    public void Matches_BackslashPath_NormalizedBeforeComparison()
    {
        Assert.True(GlobMatch.Matches("src/auth/**", @"src\auth\IAuthService.java"));
    }

    [Theory]
    [InlineData("src/auth/**", "src/auth/../booking/Evil.java")]
    [InlineData("src/auth/**", "../outside/Evil.java")]
    public void Matches_ParentTraversalSegment_AlwaysReturnsFalse(string pattern, string filePath)
    {
        Assert.False(GlobMatch.Matches(pattern, filePath));
    }

    [Fact]
    public void Matches_WildcardOnlyPattern_MatchesEverythingExceptTraversal()
    {
        Assert.True(GlobMatch.Matches("**", "any/path/File.java"));
        Assert.False(GlobMatch.Matches("**", "any/../path/File.java"));
    }
}

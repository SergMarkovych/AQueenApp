using AQueen.App.Engine.Runtime;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#323: GlobMatcher gains comma-OR so the standard contract can express
    // multiple editable roots in a single glob string. Single-pattern behavior
    // (**, prefix/**, exact) is unchanged.
    [TestClass]
    public class GlobMatcherTests
    {
        [TestMethod]
        public void Matches_MatchStar_MatchesAnything()
        {
            Assert.IsTrue(GlobMatcher.Matches("AQueenApp/Engine/Foo.cs", "**"));
            Assert.IsTrue(GlobMatcher.Matches("anything", "**"));
        }

        [TestMethod]
        public void Matches_PrefixGlob_MatchesUnderPrefixOnly()
        {
            Assert.IsTrue(GlobMatcher.Matches("src/Foo.cs", "src/**"));
            Assert.IsTrue(GlobMatcher.Matches("src/deep/nested/Foo.cs", "src/**"));
            Assert.IsFalse(GlobMatcher.Matches("other/Foo.cs", "src/**"));
            Assert.IsFalse(GlobMatcher.Matches("src", "src/**"));
        }

        [TestMethod]
        public void Matches_ExactPattern_MatchesExactPathOnly()
        {
            Assert.IsTrue(GlobMatcher.Matches("README.md", "README.md"));
            Assert.IsFalse(GlobMatcher.Matches("docs/README.md", "README.md"));
        }

        [TestMethod]
        public void Matches_BackslashPath_NormalizedToForwardSlash()
        {
            Assert.IsTrue(GlobMatcher.Matches("src\\Foo.cs", "src/**"));
        }

        [TestMethod]
        public void Matches_CommaOr_MatchesSecondSubGlob()
        {
            const string pattern = "AQueenApp/**,AQueenTypes/**,AQueenHelper/**";

            Assert.IsTrue(GlobMatcher.Matches("AQueenTypes/Contracts/Foo.cs", pattern));
        }

        [TestMethod]
        public void Matches_CommaOr_MatchesFirstSubGlob()
        {
            const string pattern = "AQueenApp/**,AQueenTypes/**,AQueenHelper/**";

            Assert.IsTrue(GlobMatcher.Matches("AQueenApp/Engine/Foo.cs", pattern));
        }

        [TestMethod]
        public void Matches_CommaOr_NoSubGlobMatches_ReturnsFalse()
        {
            const string pattern = "AQueenApp/**,AQueenTypes/**,AQueenHelper/**";

            Assert.IsFalse(GlobMatcher.Matches("tests/Fixtures/Foo.cs", pattern));
        }

        [TestMethod]
        public void Matches_CommaOr_WithSurroundingWhitespace_TrimsAndMatches()
        {
            const string pattern = "AQueenApp/** , AQueenTypes/**";

            Assert.IsTrue(GlobMatcher.Matches("AQueenTypes/Foo.cs", pattern));
        }

        [TestMethod]
        public void Matches_CommaOr_EmptySubPatternsIgnored()
        {
            // Trailing/leading/double commas produce empty sub-patterns that
            // must not match anything (and must not throw).
            Assert.IsTrue(GlobMatcher.Matches("AQueenApp/Foo.cs", "AQueenApp/**,"));
            Assert.IsFalse(GlobMatcher.Matches("other/Foo.cs", "AQueenApp/**,"));
            Assert.IsFalse(GlobMatcher.Matches("other/Foo.cs", ",,"));
        }
    }
}

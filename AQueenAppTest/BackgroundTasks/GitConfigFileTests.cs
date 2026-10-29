using AQueen.App.BackgroundTasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.BackgroundTasks
{
    // AB#879: the config reader must see the same keys and values git does, or a pointer
    // could hide behind syntax git accepts and this does not.
    [TestClass]
    public class GitConfigFileTests
    {
        [TestMethod]
        public void QuotedSubsection_KeepsItsCaseAndEscapes()
        {
            // Arrange
            const string text = "[IncludeIf \"gitdir:C:/A\\\"b/\"]\n\tPath = x\n";

            // Act
            var parsed = GitConfigFile.TryParse(text, out var entries);

            // Assert
            Assert.IsTrue(parsed);
            Assert.AreEqual(new GitConfigFile.Entry("includeif", "gitdir:C:/A\"b/", "path", "x"), entries.Single());
        }

        [TestMethod]
        public void DottedSection_IsLowercasedIntoSectionAndSubsection()
        {
            // Arrange
            const string text = "[Core.X]\n\tk = v\n";

            // Act
            var parsed = GitConfigFile.TryParse(text, out var entries);

            // Assert
            Assert.IsTrue(parsed);
            Assert.AreEqual(new GitConfigFile.Entry("core", "x", "k", "v"), entries.Single());
        }

        [TestMethod]
        [DataRow("[s]\n\tk = plain\n", "plain")]
        [DataRow("[s]\n\tk =   a  b   \n", "a  b")]
        [DataRow("[s]\n\tk = \" a ; b \" ; comment\n", " a ; b ")]
        [DataRow("[s]\n\tk = a # comment\n", "a")]
        [DataRow("[s]\n\tk = a\\\nb\n", "ab")]
        [DataRow("[s]\n\tk = a\\tb\n", "a\tb")]
        [DataRow("[s]\n\tk = a\\\\b\n", "a\\b")]
        [DataRow("[s] k = same-line", "same-line")]
        [DataRow("\uFEFF[s]\r\n\tk = crlf\r\n", "crlf")]
        [DataRow("[s]\n\tk =\n", "")]
        public void Value_IsReadAsGitReadsIt(string text, string expected)
        {
            // Act
            var parsed = GitConfigFile.TryParse(text, out var entries);

            // Assert
            Assert.IsTrue(parsed);
            Assert.AreEqual(expected, entries.Single().Value);
        }

        [TestMethod]
        public void BareKey_HasNoValue()
        {
            // Act
            var parsed = GitConfigFile.TryParse("[core]\n\tbare\n", out var entries);

            // Assert
            Assert.IsTrue(parsed);
            Assert.IsNull(entries.Single().Value);
        }

        [TestMethod]
        [DataRow("[s")]
        [DataRow("[s \"x]\n")]
        [DataRow("[s \"x\"\n")]
        [DataRow("[s x]\n")]
        [DataRow("[]\n")]
        [DataRow("[s]\n\tk = a\\q\n")]
        [DataRow("[s]\n\tk = \"open\n")]
        [DataRow("[s]\n\tk v\n")]
        [DataRow("k = v\n")]
        public void Malformed_FailsToParse(string text)
        {
            // Act
            var parsed = GitConfigFile.TryParse(text, out _);

            // Assert
            Assert.IsFalse(parsed);
        }
    }
}

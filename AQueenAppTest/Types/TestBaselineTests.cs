using System.Text.Json;
using AQueen.Types.Contracts;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Types
{
    [TestClass]
    public class TestBaselineTests
    {
        private static readonly TestBaseline Captured = TestBaseline.FromExitCodes(
            new Dictionary<string, int>(StringComparer.Ordinal) { ["dotnet test"] = 0, ["dotnet test --filter New"] = 1 });

        [TestMethod]
        public void ExitCodeCheck_MatchingTheBaselineExit_IsGreen()
            => Assert.AreEqual(BaselineVerdict.Green, Captured.Verdict(new ExitCodeCheck("dotnet test", 0)));

        [TestMethod]
        public void ExitCodeCheck_NotMatchingTheBaselineExit_IsRed()
        {
            Assert.AreEqual(BaselineVerdict.Red, Captured.Verdict(new ExitCodeCheck("dotnet test --filter New", 0)));
            Assert.AreEqual(BaselineVerdict.Red, Captured.Verdict(new ExitCodeCheck("dotnet test", 1)));
        }

        [TestMethod]
        public void ExitCodeCheck_CommandWhitespaceIsNormalized()
            => Assert.AreEqual(BaselineVerdict.Green, Captured.Verdict(new ExitCodeCheck("  dotnet\ttest ", 0)));

        [TestMethod]
        public void ExitCodeCheck_UnprobedCommand_IsUnknown()
            => Assert.AreEqual(BaselineVerdict.Unknown, Captured.Verdict(new ExitCodeCheck("dotnet build", 0)));

        [TestMethod]
        public void FileUnchangedCheck_IsGreenByDefinitionOnceCaptured()
        {
            Assert.AreEqual(BaselineVerdict.Green, Captured.Verdict(new FileUnchangedCheck("tests/**")));
            Assert.AreEqual(BaselineVerdict.Unknown, TestBaseline.NotCaptured.Verdict(new FileUnchangedCheck("tests/**")));
        }

        [TestMethod]
        public void HiddenAndDomainChecks_AreNeverProbed()
        {
            Assert.AreEqual(BaselineVerdict.Unknown, Captured.Verdict(new ReferenceTestsCheck("/ref", "dotnet test", 0)));
            Assert.AreEqual(BaselineVerdict.Unknown, Captured.Verdict(new DomainCheck("d", "r", JsonDocument.Parse("{}").RootElement)));
            Assert.AreEqual(BaselineVerdict.Unknown, Captured.Verdict(null));
        }

        [TestMethod]
        public void NotCaptured_IsUnknownForEveryCheck()
        {
            Assert.IsFalse(TestBaseline.NotCaptured.IsCaptured);
            Assert.AreEqual(BaselineVerdict.Unknown, TestBaseline.NotCaptured.Verdict(new ExitCodeCheck("dotnet test", 0)));
        }
    }
}

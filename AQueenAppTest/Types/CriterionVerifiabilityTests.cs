using System.Text.Json;
using AQueen.Types.Contracts;
using AQueen.Types.Serialization;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Types
{
    [TestClass]
    public class CriterionVerifiabilityTests
    {
        public static IEnumerable<object[]> VerifiableChecks =>
        [
            [new ExitCodeCheck("dotnet test", 0)],
            [new FileUnchangedCheck("tests/**")],
            [new ReferenceTestsCheck(@"C:\reference\tests", "dotnet test", 0)],
            [new DomainCheck("billing", "invoice-balanced", JsonDocument.Parse("{}").RootElement)],
        ];

        public static IEnumerable<object[]> HollowChecks =>
        [
            [null],
            [new ExitCodeCheck(" ", 0)],
            [new FileUnchangedCheck("")],
            [new ReferenceTestsCheck("", "dotnet test", 0)],
            [new ReferenceTestsCheck(@"C:\reference\tests", "", 0)],
            [new DomainCheck("", "rule", JsonDocument.Parse("{}").RootElement)],
            [new DomainCheck("billing", " ", JsonDocument.Parse("{}").RootElement)],
        ];

        [TestMethod]
        [DynamicData(nameof(VerifiableChecks))]
        public void ExecutableCheck_IsBornVerifiable(CheckSpec check)
        {
            Assert.IsTrue(CriterionVerifiability.IsBornVerifiable(new SuccessCriterion("c", "d", check)));
        }

        [TestMethod]
        [DynamicData(nameof(HollowChecks))]
        public void HollowCheck_Unflagged_IsNotBornVerifiable(CheckSpec check)
        {
            Assert.IsFalse(CriterionVerifiability.IsBornVerifiable(new SuccessCriterion("c", "d", check)));
        }

        [TestMethod]
        [DynamicData(nameof(HollowChecks))]
        public void HollowCheck_FlaggedProseOnly_IsBornVerifiable(CheckSpec check)
        {
            Assert.IsTrue(CriterionVerifiability.IsBornVerifiable(new SuccessCriterion("c", "d", check, ProseOnly: true)));
        }

        [TestMethod]
        public void UnverifiableUnflagged_ReturnsOnlyOffenders()
        {
            SuccessCriterion[] criteria =
            [
                new("ok", "d", new ExitCodeCheck("dotnet test", 0)),
                new("hollow", "d", null),
                new("prose", "d", null, ProseOnly: true),
            ];

            var offenders = CriterionVerifiability.UnverifiableUnflagged(criteria);

            CollectionAssert.AreEqual(new[] { "hollow" }, offenders.Select(c => c.Id).ToArray());
        }

        [TestMethod]
        public void ProseOnlyFalse_IsNotWritten_SoExistingContractJsonIsUnchanged()
        {
            var criterion = new SuccessCriterion("tests-pass", "dotnet test exits 0", new ExitCodeCheck("dotnet test", 0));

            var json = JsonSerializer.Serialize(criterion, AQueenJson.Options);

            Assert.IsFalse(json.Contains("proseOnly", StringComparison.Ordinal), json);
        }

        [TestMethod]
        public void ProseOnlyTrue_RoundTrips()
        {
            var criterion = new SuccessCriterion("ux", "the page reads well", null, ProseOnly: true);

            var json = JsonSerializer.Serialize(criterion, AQueenJson.Options);
            var back = JsonSerializer.Deserialize<SuccessCriterion>(json, AQueenJson.Options);

            StringAssert.Contains(json, "\"proseOnly\":true");
            Assert.IsTrue(back.ProseOnly);
        }
    }
}

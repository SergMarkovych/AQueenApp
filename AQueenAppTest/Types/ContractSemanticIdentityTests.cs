using System.Text.Json;
using AQueen.App.Engine.Deliberation;
using AQueen.Types.Contracts;
using AQueen.Types.Ids;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Types
{
    [TestClass]
    public class ContractSemanticIdentityTests
    {
        private static readonly SuccessCriterion TestsPass = new("tests-pass", "dotnet test exits 0", new ExitCodeCheck("dotnet test", 0));
        private static readonly SuccessCriterion TestsUntouched = new("tests-untouched", "tests unchanged", new FileUnchangedCheck("tests/**"));

        [TestMethod]
        public void SameCriteria_DifferentRunsIdsAndTimestamps_AreIdentical()
        {
            var a = Build([TestsPass, TestsUntouched]);
            var b = Build([TestsPass, TestsUntouched]);

            Assert.AreNotEqual(a.ContractId, b.ContractId);
            Assert.AreEqual(0, ContractSemanticIdentity.Differences(a, b).Count);
        }

        [TestMethod]
        public void CriterionIdsDescriptionsOrderAndHoldout_AreExcluded()
        {
            var a = Build([TestsPass, TestsUntouched]);
            var b = Build(
            [
                new SuccessCriterion("frozen", "tests/ as shipped", new FileUnchangedCheck("tests/**"), Holdout: true),
                new SuccessCriterion("suite-green", "suite passes", new ExitCodeCheck("  dotnet   test ", 0)),
            ]);

            Assert.AreEqual(0, ContractSemanticIdentity.Differences(a, b).Count);
        }

        [TestMethod]
        public void DifferentCheck_IsACriteriaDifference()
        {
            var differences = ContractSemanticIdentity.Differences(
                Build([TestsPass]),
                Build([new SuccessCriterion("tests-pass", "dotnet test exits 0", new ExitCodeCheck("dotnet test", 1))]));

            Assert.AreEqual(1, differences.Count);
            StringAssert.StartsWith(differences[0], "criteria");
        }

        [TestMethod]
        public void ExtraCriterion_IsACriteriaDifference()
        {
            var differences = ContractSemanticIdentity.Differences(Build([TestsPass]), Build([TestsPass, TestsUntouched]));

            StringAssert.StartsWith(differences.Single(), "criteria");
        }

        [TestMethod]
        public void DuplicateChecks_CountAsAMultiset()
        {
            Assert.IsFalse(ContractSemanticIdentity.AcceptanceSetsMatch([TestsPass], [TestsPass, TestsPass with { Id = "again" }]));
            Assert.IsTrue(ContractSemanticIdentity.AcceptanceSetsMatch([TestsPass, TestsUntouched], [TestsUntouched, TestsPass]));
        }

        [TestMethod]
        public void ToolSurfaceChange_IsAToolSurfaceDifference()
        {
            var a = Build([TestsPass]);
            var b = a with { AllowedActions = a.AllowedActions.Take(a.AllowedActions.Count - 1).ToList() };

            StringAssert.StartsWith(ContractSemanticIdentity.Differences(a, b).Single(), "tool surface");
        }

        [TestMethod]
        public void ForbiddenActionChange_IsAToolSurfaceDifference()
        {
            var a = Build([TestsPass]);
            var b = a with { ForbiddenActions = [] };

            StringAssert.StartsWith(ContractSemanticIdentity.Differences(a, b).Single(), "tool surface");
        }

        [TestMethod]
        public void StopConditionChange_IsAStopConditionDifference()
        {
            var a = Build([TestsPass]);

            StringAssert.StartsWith(ContractSemanticIdentity.Differences(a, a with { MaxSteps = a.MaxSteps + 1 }).Single(), "stop conditions");
            StringAssert.StartsWith(ContractSemanticIdentity.Differences(a, a with { FailureConditions = [] }).Single(), "stop conditions");
            StringAssert.StartsWith(ContractSemanticIdentity.Differences(a, a with { ProgressGuard = new ProgressGuard(9) }).Single(), "stop conditions");
        }

        [TestMethod]
        public void DomainCheckParams_CompareCanonically()
        {
            var a = new DomainCheck("billing", "balanced", JsonDocument.Parse("""{"b":1,"a":[1,2]}""").RootElement);
            var reordered = new DomainCheck("billing", "balanced", JsonDocument.Parse("""{ "a" : [1, 2], "b" : 1 }""").RootElement);
            var changed = new DomainCheck("billing", "balanced", JsonDocument.Parse("""{"a":[2,1],"b":1}""").RootElement);

            Assert.AreEqual(ContractSemanticIdentity.CheckIdentity(a), ContractSemanticIdentity.CheckIdentity(reordered));
            Assert.AreNotEqual(ContractSemanticIdentity.CheckIdentity(a), ContractSemanticIdentity.CheckIdentity(changed));
        }

        [TestMethod]
        public void CheckIdentity_NamesEveryKind()
        {
            Assert.AreEqual("exitCode:dotnet test:0", ContractSemanticIdentity.CheckIdentity(new ExitCodeCheck("dotnet  test", 0)));
            Assert.AreEqual("fileUnchanged:tests/**", ContractSemanticIdentity.CheckIdentity(new FileUnchangedCheck("tests/**")));
            Assert.AreEqual("referenceTests:/ref:dotnet test:0", ContractSemanticIdentity.CheckIdentity(new ReferenceTestsCheck("/ref", "dotnet test", 0)));
            Assert.AreEqual("none", ContractSemanticIdentity.CheckIdentity(null));
        }

        private static ExecutionContract Build(IReadOnlyList<SuccessCriterion> criteria)
            => new Planner(TimeProvider.System).BuildContract("goal", AppContext.BaseDirectory, Ulid.New(), null, criteria);
    }
}

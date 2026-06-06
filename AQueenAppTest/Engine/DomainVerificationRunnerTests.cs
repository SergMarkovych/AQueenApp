using System.Text.Json;
using AQueen.App.Engine.Repair;
using AQueen.Types;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using AQueen.Types.Time;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    [TestClass]
    public class DomainVerificationRunnerTests
    {
        private static readonly JsonElement EmptyObj = JsonDocument.Parse("{}").RootElement;

        [TestMethod]
        public async Task RunAsync_NoDomainCheckCriteria_PassesThrough()
        {
            var pack = new FakeDomainPack("billing");
            var evaluator = new FakeDomainEvaluator("billing", CriterionStatus.Pass);
            var sut = new DomainVerificationRunner([pack], [evaluator]);

            var contract = MinimalContract(
            [
                new SuccessCriterion("tests-pass", "dotnet test exits 0", new ExitCodeCheck("dotnet test", 0)),
            ]);
            IReadOnlyList<CriterionResult> antResults =
            [
                new CriterionResult("tests-pass", CriterionStatus.Pass),
            ];

            var result = await sut.RunAsync(contract, antResults, [], CancellationToken.None);

            Assert.AreSame(antResults, result, "No DomainCheck criteria — should pass-through the input reference");
            Assert.IsFalse(evaluator.WasCalled, "Evaluator must not be invoked when there are no DomainChecks");
        }

        [TestMethod]
        public async Task RunAsync_DomainCheckMatchingEvaluatorPass_CriterionPass()
        {
            var pack = new FakeDomainPack("billing");
            var evaluator = new FakeDomainEvaluator("billing", CriterionStatus.Pass);
            var sut = new DomainVerificationRunner([pack], [evaluator]);

            var contract = MinimalContract(
            [
                new SuccessCriterion("invoice-valid", "invoice passes domain rules",
                    new DomainCheck("billing", "rule-1", EmptyObj)),
            ]);
            IReadOnlyList<CriterionResult> antResults =
            [
                new CriterionResult("invoice-valid", CriterionStatus.Fail),
            ];

            var result = await sut.RunAsync(contract, antResults, [], CancellationToken.None);

            Assert.AreEqual(1, result.Count);
            Assert.AreEqual("invoice-valid", result[0].CriterionId, "Result carries the criterion's own Id");
            Assert.AreEqual(CriterionStatus.Pass, result[0].Status, "Evaluator Pass overrides the Ant's Fail");
            Assert.IsTrue(evaluator.WasCalled);
        }

        [TestMethod]
        public async Task RunAsync_DomainCheckEvaluatorFail_CriterionFail()
        {
            var pack = new FakeDomainPack("billing");
            var evaluator = new FakeDomainEvaluator("billing", CriterionStatus.Fail);
            var sut = new DomainVerificationRunner([pack], [evaluator]);

            var contract = MinimalContract(
            [
                new SuccessCriterion("invoice-valid", "invoice passes domain rules",
                    new DomainCheck("billing", "rule-1", EmptyObj)),
            ]);
            IReadOnlyList<CriterionResult> antResults =
            [
                new CriterionResult("invoice-valid", CriterionStatus.Pass),
            ];

            var result = await sut.RunAsync(contract, antResults, [], CancellationToken.None);

            Assert.AreEqual(CriterionStatus.Fail, result[0].Status, "Evaluator Fail overrides the Ant's optimistic Pass");
        }

        [TestMethod]
        public async Task RunAsync_DomainCheckUnknownDomainId_FailsClosedNoThrow()
        {
            // Pack + evaluator both present for "billing"; the contract carries a
            // DomainCheck for an unrelated, unregistered DomainId. Construction
            // succeeds (no orphan pack); the unknown id is a runtime fail-closed.
            var pack = new FakeDomainPack("billing");
            var evaluator = new FakeDomainEvaluator("billing", CriterionStatus.Pass);
            var sut = new DomainVerificationRunner([pack], [evaluator]);

            var contract = MinimalContract(
            [
                new SuccessCriterion("shipping-valid", "shipping passes domain rules",
                    new DomainCheck("shipping", "rule-9", EmptyObj)),
            ]);
            IReadOnlyList<CriterionResult> antResults =
            [
                new CriterionResult("shipping-valid", CriterionStatus.Pass),
            ];

            var result = await sut.RunAsync(contract, antResults, [], CancellationToken.None);

            Assert.AreEqual(1, result.Count);
            Assert.AreEqual(CriterionStatus.Fail, result[0].Status,
                "Unknown DomainId at runtime must fail-closed, not pass");
            Assert.IsFalse(evaluator.WasCalled, "Mismatched DomainId evaluator must not be invoked");
        }

        [TestMethod]
        public async Task RunAsync_MixedCriteria_PreservesNonDomainResults()
        {
            var pack = new FakeDomainPack("billing");
            var evaluator = new FakeDomainEvaluator("billing", CriterionStatus.Pass);
            var sut = new DomainVerificationRunner([pack], [evaluator]);

            var contract = MinimalContract(
            [
                new SuccessCriterion("exit-zero", "dotnet test exits 0", new ExitCodeCheck("dotnet test", 0)),
                new SuccessCriterion("invoice-valid", "invoice passes domain rules",
                    new DomainCheck("billing", "rule-1", EmptyObj)),
            ]);
            IReadOnlyList<CriterionResult> antResults =
            [
                new CriterionResult("exit-zero", CriterionStatus.Pass),
                new CriterionResult("invoice-valid", CriterionStatus.Fail),
            ];

            var result = await sut.RunAsync(contract, antResults, [], CancellationToken.None);

            Assert.AreEqual(2, result.Count);
            var byId = result.ToDictionary(r => r.CriterionId);
            Assert.AreEqual(CriterionStatus.Pass, byId["exit-zero"].Status, "Non-domain ExitCode result preserved verbatim");
            Assert.AreEqual(CriterionStatus.Pass, byId["invoice-valid"].Status, "Domain criterion overridden by evaluator result");
        }

        [TestMethod]
        public void Ctor_PackWithoutEvaluator_Throws()
        {
            var pack = new FakeDomainPack("billing");

            var ex = Assert.ThrowsExactly<InvalidOperationException>(
                () => new DomainVerificationRunner([pack], []));

            StringAssert.Contains(ex.Message, "billing", "Validation must name the missing DomainId");
        }

        [TestMethod]
        public void Ctor_DuplicateEvaluatorDomainId_Throws()
        {
            var e1 = new FakeDomainEvaluator("billing", CriterionStatus.Pass);
            var e2 = new FakeDomainEvaluator("billing", CriterionStatus.Fail);

            var ex = Assert.ThrowsExactly<InvalidOperationException>(
                () => new DomainVerificationRunner([], [e1, e2]));

            StringAssert.Contains(ex.Message, "billing", "Duplicate detection must name the colliding DomainId");
        }

        private sealed class FakeDomainPack(string domainId, IReadOnlyList<VerificationRule>? rules = null) : IDomainPack
        {
            public string DomainId { get; } = domainId;
            public IReadOnlyList<VerificationRule> VerificationRules { get; } = rules ?? [];
        }

        private sealed class FakeDomainEvaluator(string domainId, CriterionStatus returns) : IDomainVerificationEvaluator
        {
            public string DomainId { get; } = domainId;
            public bool WasCalled { get; private set; }

            public Task<CriterionResult> EvaluateAsync(
                DomainCheck check,
                ExecutionContract contract,
                IReadOnlyList<ExecutionLedgerEntry> ledger,
                CancellationToken ct)
            {
                WasCalled = true;
                // Return the evaluator-owned RuleId as the id to prove the runner
                // forces the criterion's own Id back onto the result.
                return Task.FromResult(new CriterionResult(check.RuleId, returns));
            }
        }

        private static ExecutionContract MinimalContract(IReadOnlyList<SuccessCriterion> successCriteria)
        {
            var now = DateTimeOffset.UtcNow;
            return new ExecutionContract(
                ContractId: Ulid.New(),
                RunId: Ulid.New(),
                TaskId: Ulid.New(),
                ParentContractId: null,
                Goal: "test",
                Environment: new EnvironmentSpec(EnvironmentKind.Ide, "wd", "dotnet test"),
                SuccessCriteria: successCriteria,
                FailureConditions: [],
                VerificationRules: [],
                AllowedActions: [],
                ForbiddenActions: [],
                ObservationSchema: EmptyObj,
                MaxSteps: 1,
                Timeout: new Duration(TimeSpan.FromMinutes(1)),
                TokenBudget: 1000,
                CostBudget: new Money("USD", "0"),
                AutonomyLevel: AutonomyLevel.Bounded,
                RuntimePolicyRef: "v1-default",
                TracePolicyRef: "v1-default",
                ModelProfileRef: "fake-model",
                CreatedAt: now,
                SealedAt: now,
                ExpiresAt: now.AddMinutes(1));
        }
    }
}

using System.Text.Json;
using AQueen.App.Engine.Deliberation;
using AQueen.App.Engine.Repair;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using AQueen.Types.Time;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // ADR-0011 Phase 3: the Planner seals a DomainContext into the contract and
    // maps the registered pack's VerificationRules into SuccessCriteria carrying
    // DomainChecks — the only path the DomainVerificationRunner scores.
    [TestClass]
    public class DomainPlanningTests
    {
        private static readonly JsonElement EmptyObj = JsonDocument.Parse("{}").RootElement;

        [TestMethod]
        public void Plan_MatchingDomain_SealsDomainAndAppendsDomainCriteria()
        {
            // Retrieve
            var pack = new FakeDomainPack("billing",
            [
                new VerificationRule("invoice-balanced", ActionKind.EditFile,
                    new DomainCheck("billing", "invoice-balanced", EmptyObj)),
            ]);
            var planner = new Planner(TimeProvider.System, [pack]);
            var domain = new DomainContext("billing", EmptyObj);

            // Action
            var contract = planner.Plan("make it balance", WorkingDir(), Ulid.New(), domain);

            // Assert-contains
            Assert.IsNotNull(contract.Domain, "Domain must be sealed into the contract");
            Assert.AreEqual("billing", contract.Domain.DomainId);

            var domainCriterion = contract.SuccessCriteria
                .SingleOrDefault(c => c.Id == "invoice-balanced");
            Assert.IsNotNull(domainCriterion, "Pack rule must be mapped to a SuccessCriterion");
            Assert.IsInstanceOfType<DomainCheck>(domainCriterion.Check,
                "Mapped criterion must carry the pack rule's DomainCheck");
            Assert.AreEqual("invoice-balanced", ((DomainCheck)domainCriterion.Check).RuleId);
        }

        [TestMethod]
        public void Plan_MatchingDomain_ContractPassesValidateBeforeExecuteGate()
        {
            // Cross-layer invariant the AB#530 gate depends on: the Planner's
            // domain path APPENDS DomainChecks onto the base machine-checkable
            // criteria (never replaces them), so a domain run's sealed contract
            // always passes ContractValidator.Validate and is never blocked
            // before execution. Pins the implicit coupling between Planner and
            // the validate_before_execute gate so a future domain-only Planner
            // path fails here loudly instead of breaking runs in production.
            var pack = new FakeDomainPack("billing",
            [
                new VerificationRule("invoice-balanced", ActionKind.EditFile,
                    new DomainCheck("billing", "invoice-balanced", EmptyObj)),
            ]);
            var planner = new Planner(TimeProvider.System, [pack]);
            var domain = new DomainContext("billing", EmptyObj);

            var contract = planner.Plan("make it balance", WorkingDir(), Ulid.New(), domain);

            var violations = ContractValidator.Validate(contract, ActionCapabilityTable.Default);
            Assert.AreEqual(0, violations.Count,
                "A domain-path Planner contract must pass the validate_before_execute gate: "
                + string.Join("; ", violations));
        }

        [TestMethod]
        public void Plan_DomainNull_NoDomainCriteriaAndDomainUnset()
        {
            var pack = new FakeDomainPack("billing",
            [
                new VerificationRule("invoice-balanced", ActionKind.EditFile,
                    new DomainCheck("billing", "invoice-balanced", EmptyObj)),
            ]);
            var planner = new Planner(TimeProvider.System, [pack]);

            var contract = planner.Plan("make it balance", WorkingDir(), Ulid.New(), domain: null);

            Assert.IsNull(contract.Domain, "Domain must stay null for domain-agnostic runs");
            Assert.IsFalse(contract.SuccessCriteria.Any(c => c.Check is DomainCheck),
                "No DomainCheck criteria when no domain is selected");
        }

        [TestMethod]
        public void Plan_UnknownDomainId_Throws()
        {
            var pack = new FakeDomainPack("billing", []);
            var planner = new Planner(TimeProvider.System, [pack]);
            var domain = new DomainContext("shipping", EmptyObj);

            var ex = Assert.ThrowsExactly<InvalidOperationException>(
                () => planner.Plan("ship it", WorkingDir(), Ulid.New(), domain));

            StringAssert.Contains(ex.Message, "shipping",
                "Plan-time failure must name the unregistered DomainId");
        }

        [TestMethod]
        public async Task PlanThenScore_DomainCriterionReflectsEvaluatorVerdict_Fail()
        {
            // The ADR-0011 Phase 3 verifiable-end: a Planner-built contract's
            // domain criterion flows through the DomainVerificationRunner and
            // takes the evaluator's verdict (closes Phase 2's deferred e2e).
            var pack = new FakeDomainPack("billing",
            [
                new VerificationRule("invoice-balanced", ActionKind.EditFile,
                    new DomainCheck("billing", "invoice-balanced", EmptyObj)),
            ]);
            var planner = new Planner(TimeProvider.System, [pack]);
            var domain = new DomainContext("billing", EmptyObj);
            var contract = planner.Plan("make it balance", WorkingDir(), Ulid.New(), domain);

            var evaluator = new FakeDomainEvaluator("billing", CriterionStatus.Fail);
            var runner = new DomainVerificationRunner([pack], [evaluator]);

            // The Ant optimistically marked the domain criterion Pass in-loop.
            IReadOnlyList<CriterionResult> antResults = contract.SuccessCriteria
                .Select(c => new CriterionResult(c.Id, CriterionStatus.Pass))
                .ToList();

            var scored = await runner.RunAsync(contract, antResults, [], CancellationToken.None);

            var byId = scored.ToDictionary(r => r.CriterionId, StringComparer.Ordinal);
            Assert.AreEqual(CriterionStatus.Fail, byId["invoice-balanced"].Status,
                "Domain criterion must take the evaluator's Fail verdict end-to-end");
            Assert.IsTrue(evaluator.WasCalled);
        }

        [TestMethod]
        public async Task PlanThenScore_DomainCriterionReflectsEvaluatorVerdict_Pass()
        {
            var pack = new FakeDomainPack("billing",
            [
                new VerificationRule("invoice-balanced", ActionKind.EditFile,
                    new DomainCheck("billing", "invoice-balanced", EmptyObj)),
            ]);
            var planner = new Planner(TimeProvider.System, [pack]);
            var domain = new DomainContext("billing", EmptyObj);
            var contract = planner.Plan("make it balance", WorkingDir(), Ulid.New(), domain);

            var evaluator = new FakeDomainEvaluator("billing", CriterionStatus.Pass);
            var runner = new DomainVerificationRunner([pack], [evaluator]);

            IReadOnlyList<CriterionResult> antResults = contract.SuccessCriteria
                .Select(c => new CriterionResult(c.Id, CriterionStatus.Fail))
                .ToList();

            var scored = await runner.RunAsync(contract, antResults, [], CancellationToken.None);

            var byId = scored.ToDictionary(r => r.CriterionId, StringComparer.Ordinal);
            Assert.AreEqual(CriterionStatus.Pass, byId["invoice-balanced"].Status,
                "Domain criterion must take the evaluator's Pass verdict end-to-end");
        }

        // A real working dir is required: Planner.Plan enumerates the project
        // layout to compute the editable glob. The test directory itself works.
        private static string WorkingDir() => AppContext.BaseDirectory;

        private sealed class FakeDomainPack(string domainId, IReadOnlyList<VerificationRule> rules) : IDomainPack
        {
            public string DomainId { get; } = domainId;
            public IReadOnlyList<VerificationRule> VerificationRules { get; } = rules;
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
                return Task.FromResult(new CriterionResult(check.RuleId, returns));
            }
        }
    }
}

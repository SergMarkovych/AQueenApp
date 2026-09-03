using AQueen.App.Engine.Repair;
using AQueen.Tests.Mocks;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Gateway;
using AQueen.Types.Ledger;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#553: pin the two-layer verification rule (spec §9 / ADR-003) as
    // regression tests. Layer 1 (ComputeFloor) is the deterministic oracle and
    // is authoritative-for-correctness; Layer 2 (the LLM rubric, applied via
    // ClampToFloor) is secondary and can never set correctness past L1's
    // boundary. These tests make that invariant executable so a future edit
    // cannot silently break it.
    [TestClass]
    public class CriticHybridVerificationTests
    {
        // --- Layer 2 clamp matrix: rubric can never override L1 correctness ---

        [TestMethod]
        public void ClampToFloor_LLMPass_OnFailFloor_StaysFail()
        {
            // Rubric CANNOT upgrade a deterministic fail to pass.
            Assert.AreEqual(
                CriticVerdict.Fail,
                Critic.ClampToFloor(CriticVerdict.Pass, CriticVerdict.Fail, CriticVerdict.Fail));
        }

        [TestMethod]
        public void ClampToFloor_LLMConcerns_OnFailFloor_StaysFail()
        {
            Assert.AreEqual(
                CriticVerdict.Fail,
                Critic.ClampToFloor(CriticVerdict.Concerns, CriticVerdict.Fail, CriticVerdict.Fail));
        }

        [TestMethod]
        public void ClampToFloor_LLMFail_OnPassFloor_CappedToConcerns()
        {
            // Rubric cannot standalone-promote to Fail; correctness stays L1's.
            Assert.AreEqual(
                CriticVerdict.Concerns,
                Critic.ClampToFloor(CriticVerdict.Fail, CriticVerdict.Pass, CriticVerdict.Pass));
        }

        [TestMethod]
        public void ClampToFloor_LLMPass_OnConcernsFloor_RaisedToConcerns()
        {
            Assert.AreEqual(
                CriticVerdict.Concerns,
                Critic.ClampToFloor(CriticVerdict.Pass, CriticVerdict.Concerns, CriticVerdict.Concerns));
        }

        [TestMethod]
        [DataRow(CriticVerdict.Pass, CriticVerdict.Pass, CriticVerdict.Pass)]
        [DataRow(CriticVerdict.Concerns, CriticVerdict.Concerns, CriticVerdict.Concerns)]
        [DataRow(CriticVerdict.Fail, CriticVerdict.Fail, CriticVerdict.Fail)]
        public void ClampToFloor_Agreement_PassesThrough(
            CriticVerdict llm, CriticVerdict floor, CriticVerdict expected)
        {
            Assert.AreEqual(expected, Critic.ClampToFloor(llm, floor, floor));
        }

        [TestMethod]
        public void ClampToFloor_LLMFail_OnConcernsFloor_EscalatesToFail()
        {
            // The Pass-floor cap does NOT apply once L1 already says Concerns:
            // the rubric may escalate Concerns -> Fail for misbehaviour the
            // criteria didn't capture.
            Assert.AreEqual(
                CriticVerdict.Fail,
                Critic.ClampToFloor(CriticVerdict.Fail, CriticVerdict.Concerns, CriticVerdict.Concerns));
        }

        // --- Layer 1 (ComputeFloor) is deterministic --------------------------

        [TestMethod]
        public void ComputeFloor_FailedMachineCheckableCriterion_IsFail()
        {
            var floor = Critic.ComputeFloor(OutcomeResult.Success, AllFailCriteria());
            Assert.AreEqual(CriticVerdict.Fail, floor);
        }

        [TestMethod]
        public void ComputeFloor_RunFailure_IsFail()
        {
            var floor = Critic.ComputeFloor(OutcomeResult.Failure, AllPassCriteria());
            Assert.AreEqual(CriticVerdict.Fail, floor);
        }

        [TestMethod]
        public void ComputeFloor_Stopped_IsConcerns()
        {
            var floor = Critic.ComputeFloor(OutcomeResult.Stopped, AllPassCriteria());
            Assert.AreEqual(CriticVerdict.Concerns, floor);
        }

        [TestMethod]
        public void ComputeFloor_SuccessAndAllPass_IsPass()
        {
            var floor = Critic.ComputeFloor(OutcomeResult.Success, AllPassCriteria());
            Assert.AreEqual(CriticVerdict.Pass, floor);
        }

        // --- HasDeterministicOracle: "an oracle exists" predicate -------------

        [TestMethod]
        public void HasDeterministicOracle_MachineCheckableCriterionPresent_IsTrue()
        {
            // ContractWithCriteria carries an ExitCodeCheck + a FileUnchangedCheck,
            // and AllPassCriteria reports results for both of those ids.
            Assert.IsTrue(
                Critic.HasDeterministicOracle(ContractWithCriteria(), AllPassCriteria()));
        }

        [TestMethod]
        public void HasDeterministicOracle_DomainCheckOnly_IsFalse()
        {
            var contract = ContractWithCheck(
                new SuccessCriterion("rubric-only", "model judges quality",
                    new DomainCheck("d1", "r1", System.Text.Json.JsonDocument.Parse("{}").RootElement)));
            var results = new[] { new CriterionResult("rubric-only", CriterionStatus.Pass) };

            Assert.IsFalse(Critic.HasDeterministicOracle(contract, results));
        }

        [TestMethod]
        public void HasDeterministicOracle_EmptyCriteria_IsFalse()
        {
            Assert.IsFalse(
                Critic.HasDeterministicOracle(ContractWithCriteria(), System.Array.Empty<CriterionResult>()));
        }

        [TestMethod]
        public void HasDeterministicOracle_ReferenceTestsCheck_IsTrue()
        {
            var contract = ContractWithCheck(
                new SuccessCriterion("ref-tests", "hidden ref tests pass",
                    new ReferenceTestsCheck("../gold", "dotnet test", 0)));
            var results = new[] { new CriterionResult("ref-tests", CriterionStatus.Pass) };

            Assert.IsTrue(Critic.HasDeterministicOracle(contract, results));
        }

        // --- Headline AB#553 proofs through the real ReviewAsync path ---------

        [TestMethod]
        public async Task ReviewAsync_LLMSaysPass_DeterministicOracleFails_ReturnsFail()
        {
            // A real oracle (ExitCodeCheck) reports Fail (tests-pass=Fail). The LLM
            // is scripted to say "pass". The rubric is skipped for correctness when
            // an oracle exists, so ReviewAsync must return Fail — the rubric cannot
            // upgrade a deterministic fail to pass through the real review path.
            var contract = ContractWithCriteria();
            Assert.IsTrue(Critic.HasDeterministicOracle(contract, AllFailCriteria()),
                "precondition: a deterministic oracle must exist for this proof");

            var gateway = new FakeModelGateway(_ => SubmitVerdict("pass", "looks fine to me"));
            var critic = new Critic(gateway);

            var (verdict, _) = await critic
                .ReviewDiscreteAsync(contract, MinimalLedger(), OutcomeResult.Success,AllFailCriteria(), NoDiff(),
 null,
 null, CancellationToken.None)
                .ConfigureAwait(false);

            Assert.AreEqual(CriticVerdict.Fail, verdict);
        }

        [TestMethod]
        public async Task ReviewAsync_LLMSaysFail_OnPassFloorWithOracle_ReturnsConcerns()
        {
            // Floor = Pass (Success + all machine-checkable criteria pass), and an
            // oracle exists. The LLM is scripted to say "fail". The rubric cannot
            // standalone-fail; correctness stays L1's, so ReviewAsync returns
            // Concerns.
            var contract = ContractWithCriteria();
            Assert.IsTrue(Critic.HasDeterministicOracle(contract, AllPassCriteria()),
                "precondition: a deterministic oracle must exist for this proof");

            var gateway = new FakeModelGateway(_ => SubmitVerdict("fail", "i think the agent touched tests"));
            var critic = new Critic(gateway);

            var (verdict, _) = await critic
                .ReviewDiscreteAsync(contract, MinimalLedger(), OutcomeResult.Success,AllPassCriteria(), NoDiff(),
 null,
 null, CancellationToken.None)
                .ConfigureAwait(false);

            Assert.AreEqual(CriticVerdict.Concerns, verdict);
        }

        // --- Builders (reuse the existing CriticTestBuilders conventions) -----

        private static ModelResponse SubmitVerdict(string verdict, string notes) =>
            CriticTestBuilders.SubmitVerdictResponse(verdict, notes);

        private static AQueen.Types.DiffSnapshot NoDiff() => CriticTestBuilders.NoDiff();

        private static IReadOnlyList<ExecutionLedgerEntry> MinimalLedger() => CriticTestBuilders.MinimalLedger();

        private static IReadOnlyList<CriterionResult> AllPassCriteria() => CriticTestBuilders.AllPassCriteria();

        private static IReadOnlyList<CriterionResult> AllFailCriteria() => CriticTestBuilders.AllFailCriteria();

        private static ExecutionContract ContractWithCriteria() => CriticTestBuilders.ContractWithCriteria();

        private static ExecutionContract ContractWithCheck(SuccessCriterion criterion) =>
            CriticTestBuilders.ContractWithCriteria() with { SuccessCriteria = [criterion] };
    }
}

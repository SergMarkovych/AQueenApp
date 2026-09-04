using System.Text.Json;
using AQueen.Tests.Engine;
using AQueen.Types.Contracts;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Types
{
    // AB#783. AB#749 built the withholding seam and tested it, but nothing in production
    // ever set Holdout=true -- it appeared only in test fixtures -- so the mechanism was
    // inert and every criterion reached every producer. These cover the half that chooses
    // WHICH criteria are withheld, and the audit that checks the choice actually held.
    [TestClass]
    public class HoldoutRotationTests
    {
        private static SuccessCriterion Machine(string id) =>
            new(id, $"description for {id}", new ExitCodeCheck($"dotnet test --filter {id}", 0));

        private static SuccessCriterion Domain(string id) =>
            new(id, $"domain rule {id}", new DomainCheck("dom", id, JsonDocument.Parse("{}").RootElement));

        private static IReadOnlyList<SuccessCriterion> FourMachineCriteria() =>
            [Machine("tests-pass"), Machine("tests-untouched"), Machine("perf-budget"), Machine("lint-clean")];

        [TestMethod]
        public void Disabled_ReturnsInputUnchanged()
        {
            // The off path must be identical, not merely equivalent: if disabling the
            // feature still rebuilt the list, turning it off would itself be a change.
            var input = FourMachineCriteria();

            var result = HoldoutSelector.Apply(input, "run-1", holdoutCount: 0);

            Assert.AreSame(input, result);
        }

        [TestMethod]
        public void SameSeed_SelectsIdenticalSubset()
        {
            // Determinism is what keeps a run replayable: the same run id must rebuild
            // the same contract, or replay silently judges a different one.
            var a = HoldoutSelector.Apply(FourMachineCriteria(), "run-abc", 1);
            var b = HoldoutSelector.Apply(FourMachineCriteria(), "run-abc", 1);

            CollectionAssert.AreEqual(HeldIds(a), HeldIds(b));
        }

        [TestMethod]
        public void DifferentSeeds_EventuallySelectDifferentSubsets()
        {
            // Rotation is the whole point. If every run withheld the same criterion the
            // set would decay through repetition while every other test still passed.
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < 25; i++)
            {
                var held = HeldIds(HoldoutSelector.Apply(FourMachineCriteria(), $"run-{i}", 1));
                seen.Add(string.Join(",", held));
            }

            Assert.IsTrue(seen.Count > 1, $"selection never varied across 25 seeds: {string.Join(" | ", seen)}");
        }

        [TestMethod]
        public void AlwaysLeavesAtLeastOneVisibleMachineCheckableCriterion()
        {
            // ContractValidator blocks a contract whose machine-checkable criteria are ALL
            // holdout. The selector must respect that at its own boundary rather than
            // emitting a contract that fails validation at runtime.
            for (var i = 0; i < 25; i++)
            {
                var result = HoldoutSelector.Apply(FourMachineCriteria(), $"run-{i}", holdoutCount: 99);
                var visibleMachine = result.Count(c => !c.Holdout && c.Check is ExitCodeCheck);

                Assert.IsTrue(visibleMachine >= 1, $"seed run-{i} withheld every machine-checkable criterion");
            }
        }

        [TestMethod]
        public void NeverSelectsNonMachineCheckableCriteria()
        {
            // Withholding a DomainCheck hides nothing falsifiable (no deterministic
            // oracle) and only starves the producer of context.
            IReadOnlyList<SuccessCriterion> mixed =
                [Machine("tests-pass"), Machine("lint-clean"), Domain("style-guide"), Domain("naming")];

            var result = HoldoutSelector.Apply(mixed, "run-x", holdoutCount: 3);

            Assert.IsFalse(result.Any(c => c.Holdout && c.Check is DomainCheck));
        }

        [TestMethod]
        public void AuthorMarkedHoldout_IsPreserved_AndCountsTowardTotal()
        {
            IReadOnlyList<SuccessCriterion> withAuthorHoldout =
            [
                Machine("tests-pass"),
                Machine("lint-clean"),
                new("hidden-suite", "author withheld this", new ExitCodeCheck("dotnet test --filter Hidden", 0), Holdout: true),
            ];

            var result = HoldoutSelector.Apply(withAuthorHoldout, "run-y", holdoutCount: 1);

            Assert.IsTrue(result.Single(c => c.Id == "hidden-suite").Holdout, "author holdout was cleared");
            Assert.AreEqual(1, result.Count(c => c.Holdout), "a second criterion was withheld on top of the author's");
        }

        [TestMethod]
        public void SingleMachineCheckableCriterion_WithholdsNothing()
        {
            IReadOnlyList<SuccessCriterion> one = [Machine("tests-pass")];

            var result = HoldoutSelector.Apply(one, "run-z", holdoutCount: 1);

            Assert.IsFalse(result.Any(c => c.Holdout));
        }

        // --- leakage audit -------------------------------------------------------

        [TestMethod]
        public void Audit_PlantedLeak_IsDetected()
        {
            // NEGATIVE CONTROL, and the most important test here. An audit that can only
            // ever report "clean" proves nothing -- without this, a broken detector and a
            // genuinely clean surface are indistinguishable.
            var contract = ContractWith(HoldoutSelector.Apply(FourMachineCriteria(), "run-leak", 1));
            var held = contract.SuccessCriteria.First(c => c.Holdout);
            var surface = $"Goal: fix it\nRun: {((ExitCodeCheck)held.Check).Command}\n";

            var leaks = HoldoutLeakageAudit.FindLeaks(contract, surface);

            CollectionAssert.Contains(leaks.ToList(), held.Id);
        }

        [TestMethod]
        public void Audit_CleanProducerSurface_ReportsNoLeak()
        {
            var contract = ContractWith(HoldoutSelector.Apply(FourMachineCriteria(), "run-clean", 1));
            var surface = string.Join(
                "\n",
                contract.ProducerVisibleCriteria().Select(c => c.Description));

            Assert.AreEqual(0, HoldoutLeakageAudit.FindLeaks(contract, surface).Count);
        }

        [TestMethod]
        public void Audit_IsCaseInsensitive()
        {
            // A surface that lowercases a test filter is still a leak.
            var contract = ContractWith(HoldoutSelector.Apply(FourMachineCriteria(), "run-case", 1));
            var held = contract.SuccessCriteria.First(c => c.Holdout);

            var leaks = HoldoutLeakageAudit.FindLeaks(contract, held.Id.ToUpperInvariant());

            CollectionAssert.Contains(leaks.ToList(), held.Id);
        }

        [TestMethod]
        public void Audit_IgnoresVisibleCriteria()
        {
            // Only withheld criteria can leak; a visible one appearing in the prompt is
            // the system working, and flagging it would make the audit noise.
            var contract = ContractWith(HoldoutSelector.Apply(FourMachineCriteria(), "run-vis", 1));
            var visible = contract.ProducerVisibleCriteria().First();

            Assert.AreEqual(0, HoldoutLeakageAudit.FindLeaks(contract, visible.Description).Count);
        }

        private static List<string> HeldIds(IReadOnlyList<SuccessCriterion> criteria) =>
            criteria.Where(c => c.Holdout).Select(c => c.Id).OrderBy(x => x, StringComparer.Ordinal).ToList();

        // Reuses the real contract shape from CriticTestBuilders, swapping in the
        // criteria under test, so these exercise the production record rather than a
        // hand-rolled stand-in.
        private static ExecutionContract ContractWith(IReadOnlyList<SuccessCriterion> criteria) =>
            CriticTestBuilders.ContractWithCriteria() with { SuccessCriteria = criteria };
    }
}

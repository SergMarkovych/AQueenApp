using AQueen.App.Engine.Runtime;
using AQueen.Types.Contracts;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#881: CriterionCommands memoizes a command's run, its assertion canary and its failure
    // reason per tree generation, so an advance makes the next grading run them again.
    [TestClass]
    public class CriterionCommandsTreeGenerationTests
    {
        private string _root;

        [TestInitialize]
        public void Setup()
        {
            _root = Path.Combine(Path.GetTempPath(), $"aqueen-ab881-cc-{Guid.NewGuid():N}");
            Directory.CreateDirectory(_root);
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        [TestMethod]
        public async Task SameGeneration_RunsTheCommandAndTheCanaryOnce()
        {
            // Arrange
            var (commands, check, counts, _) = Build(_ => CanaryOutcome.Held);

            // Act
            var first = await commands.PassesAsync(check, CancellationToken.None);
            var second = await commands.PassesAsync(check, CancellationToken.None);

            // Assert
            Assert.IsTrue(first && second, commands.FailureOf(check));
            Assert.AreEqual((1, 1), (counts.Runs, counts.Canaries));
        }

        [TestMethod]
        public async Task AdvancedGeneration_RunsTheCommandAndTheCanaryAgain()
        {
            // Arrange
            var (commands, check, counts, generation) = Build(_ => CanaryOutcome.Held);
            await commands.PassesAsync(check, CancellationToken.None);

            // Act
            generation.Advance();
            var passes = await commands.PassesAsync(check, CancellationToken.None);

            // Assert
            Assert.IsTrue(passes, commands.FailureOf(check));
            Assert.AreEqual((2, 2), (counts.Runs, counts.Canaries));
        }

        [TestMethod]
        public async Task AdvancedGeneration_DoesNotKeepTheEarlierFailureOrCanary()
        {
            // Arrange — the canary does not hold in generation 0 and holds in generation 1.
            var (commands, check, _, generation) = Build(g => g == 0 ? CanaryOutcome.NotHeld : CanaryOutcome.Held);
            Assert.IsFalse(await commands.PassesAsync(check, CancellationToken.None));
            Assert.AreEqual("canary at generation 0", commands.FailureOf(check));

            // Act
            generation.Advance();
            var passes = await commands.PassesAsync(check, CancellationToken.None);

            // Assert
            Assert.IsTrue(passes);
            Assert.IsNull(commands.FailureOf(check), "the failure was recorded for the earlier tree");
            Assert.AreEqual(CanaryOutcome.Held, commands.CanaryOf(check).Outcome);
        }

        [TestMethod]
        public void JournalKindOf_IsUnsuffixedAtTheStepsGeneration_AndNamesALaterOne()
        {
            // Arrange
            var generation = new TreeGeneration();
            generation.Advance();
            var madeAt = generation.Value;

            // Act
            var atMadeAt = generation.JournalKindOf("criterion-run ", "dotnet   test", madeAt);
            generation.Advance();
            var later = generation.JournalKindOf("criterion-run ", "dotnet   test", madeAt);

            // Assert
            Assert.AreEqual(("criterion-run dotnet test", "criterion-run dotnet test @tree2"), (atMadeAt, later));
        }

        [TestMethod]
        public async Task PlainCriterion_ExitCodeOfAnEarlierGeneration_IsUnknownAndFails()
        {
            // Arrange — the loop's green exit code was recorded at generation 0.
            var generation = new TreeGeneration();
            var commands = CriterionCommands.For(ContractFactory.IdeContract(_root), 0, generation: generation, testExitCodeGeneration: 0);
            var plain = new ExitCodeCheck("dotnet test", 0);
            Assert.IsTrue(await commands.PassesAsync(plain, CancellationToken.None), "graded on the tree the exit code describes");

            // Act
            generation.Advance();
            var passes = await commands.PassesAsync(plain, CancellationToken.None);

            // Assert
            Assert.IsFalse(passes, "an exit code of an earlier tree is unknown, never a pass");
        }

        [TestMethod]
        public async Task PlainBaselineCriterion_ExitCodeOfAnEarlierGeneration_FailsBeforeRunning()
        {
            // Arrange
            var generation = new TreeGeneration();
            generation.Advance();
            var contract = ContractFactory.IdeContract(_root);
            var check = (ExitCodeCheck)contract.SuccessCriteria.Single(c => string.Equals(c.Id, "tests-pass", StringComparison.Ordinal)).Check;
            var runs = 0;
            var commands = CriterionCommands.For(contract, 0, (_, _) =>
            {
                runs++;
                return Task.FromResult(new CriterionRun(0, true, null, 1, ["A.B.C"], ["A.B.C"]));
            }, generation: generation, testExitCodeGeneration: 0);

            // Act
            var passes = await commands.PassesAsync(check, CancellationToken.None);

            // Assert
            Assert.IsFalse(passes);
            Assert.AreEqual("the test command exited unknown, expected 0", commands.FailureOf(check));
            Assert.AreEqual(0, runs);
        }

        private (CriterionCommands Commands, ExitCodeCheck Check, Counts Counts, TreeGeneration Generation) Build(Func<int, CanaryOutcome> canaryAt)
        {
            var contract = ContractFactory.IdeContract(_root);
            var check = new ExitCodeCheck("dotnet test --filter A", 0) { RequireBaselineTests = true };
            var generation = new TreeGeneration();
            var counts = new Counts();
            var commands = CriterionCommands.For(
                contract,
                0,
                (_, _) =>
                {
                    counts.Runs++;
                    return Task.FromResult(new CriterionRun(0, true, null, 1, ["A.B.C"], ["A.B.C"]));
                },
                canary: (_, _) =>
                {
                    counts.Canaries++;
                    return Task.FromResult(new CanaryVerdict(canaryAt(generation.Value), $"canary at generation {generation.Value}", []));
                },
                generation: generation);
            return (commands, check, counts, generation);
        }

        private sealed class Counts
        {
            public int Runs { get; set; }

            public int Canaries { get; set; }
        }
    }
}

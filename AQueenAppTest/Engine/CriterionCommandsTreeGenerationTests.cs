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

        private (CriterionCommands Commands, ExitCodeCheck Check, Counts Counts, TreeGeneration Generation) Build(Func<int, CanaryOutcome> canaryAt)
        {
            var contract = ContractFactory.IdeContract(_root);
            var check = (ExitCodeCheck)contract.SuccessCriteria.Single(c => string.Equals(c.Id, "tests-pass", StringComparison.Ordinal)).Check;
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

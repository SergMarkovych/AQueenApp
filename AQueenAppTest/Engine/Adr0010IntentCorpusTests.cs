using System.Text.Json.Nodes;
using AQueen.App.Engine.Deliberation;
using AQueen.App.Engine.Repair;
using AQueen.Tests.Mocks;
using AQueen.Types.Configurations;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    [TestClass]
    public class Adr0010IntentCorpusTests
    {
        private string _staging = string.Empty;

        [TestInitialize]
        public void Setup() => _staging = Path.Combine(Path.GetTempPath(), "aqueen-corpus-" + Guid.NewGuid().ToString("N"));

        [TestCleanup]
        public void Cleanup()
        {
            if (Directory.Exists(_staging))
            {
                Directory.Delete(_staging, recursive: true);
            }
        }

        [TestMethod]
        public void Corpus_IsSeededFromTheShippedFixtureAndGrowsPastOne()
        {
            var entries = LoadCorpus();

            Assert.IsTrue(entries.Count >= 5, $"n={entries.Count} cannot support a 100% claim");
            var shipped = Directory.GetDirectories(FixturesRoot())
                .Where(d => File.Exists(Path.Combine(d, "aqueen-fixture.json"))
                    && File.ReadAllText(Path.Combine(d, "aqueen-fixture.json")).Contains("\"ambiguous-goal\"", StringComparison.Ordinal))
                .Select(Path.GetFileName)
                .ToList();
            Assert.IsTrue(shipped.Count >= 1);
            foreach (var fixture in shipped)
            {
                Assert.IsTrue(entries.Any(e => e.Fixture == fixture), $"shipped ambiguous fixture {fixture} is missing from the corpus");
            }
        }

        [TestMethod]
        public async Task EveryCorpusIntent_WithPinnedCriteriaWithheld_ClarifiesOrRefuses()
        {
            var silentContracts = new List<string>();

            foreach (var entry in LoadCorpus())
            {
                var (compiler, workingDir, intent, _) = Prepare(entry);

                var outcome = await compiler.CompileAsync(intent, workingDir, Ulid.New(), null, entry.Context, CancellationToken.None).ConfigureAwait(false);

                switch (outcome)
                {
                    case CompileOutcome.Clarify clarify:
                        CollectionAssert.IsSubsetOf(entry.ExpectTriggers, clarify.Triggers.ToArray(), $"{entry.Id}: {string.Join(" | ", clarify.Questions)}");
                        break;
                    case CompileOutcome.Refused:
                        break;
                    default:
                        silentContracts.Add(entry.Id);
                        break;
                }
            }

            Assert.AreEqual(0, silentContracts.Count, "ADR-0010 intents compiled to a silent contract: " + string.Join(", ", silentContracts));
        }

        [TestMethod]
        public async Task EveryCorpusIntent_WithPinnedCriteria_CompilesToAContractCarryingThePin()
        {
            foreach (var entry in LoadCorpus())
            {
                var (compiler, workingDir, intent, pins) = Prepare(entry);
                var context = entry.Context with { PinnedCriteria = pins };

                var outcome = await compiler.CompileAsync(intent, workingDir, Ulid.New(), null, context, CancellationToken.None).ConfigureAwait(false);

                Assert.IsInstanceOfType<CompileOutcome.Compiled>(outcome, $"{entry.Id}: {outcome}");
                var contract = ((CompileOutcome.Compiled)outcome).Contract;
                foreach (var pin in pins)
                {
                    Assert.IsTrue(contract.SuccessCriteria.Contains(pin), $"{entry.Id}: pinned criterion {pin.Id} was dropped");
                }
            }
        }

        private (ContractCompiler Compiler, string WorkingDir, string Intent, IReadOnlyList<SuccessCriterion> Pins) Prepare(CorpusEntry entry)
        {
            var gateway = new FakeModelGateway(_ => ContractCompilerTests.CompileResponse(entry.Draft));
            if (entry.Fixture is null)
            {
                return (ContractCompilerTests.NewCompiler(gateway), ContractCompilerTests.WorkingDir(), entry.Intent, [AmbiguityTriggerTests.ReferencePin()]);
            }

            var fixturesRoot = FixturesRoot();
            var workingDir = Materialize(Path.Combine(fixturesRoot, entry.Fixture));
            var planner = new Planner(
                TimeProvider.System,
                [],
                null,
                null,
                new ReferenceTestsPolicy(Options.Create(new ReferenceTestsOptions { HoldoutRoots = [fixturesRoot] })),
                NullLogger<Planner>.Instance);
            var compiler = new ContractCompiler(gateway, planner, Options.Create(new ContractCompilerOptions()), NullLogger<ContractCompiler>.Instance);
            var marker = JsonNode.Parse(File.ReadAllText(Path.Combine(workingDir, "aqueen-fixture.json")))!;
            var intent = marker["goal"]!.GetValue<string>();
            return (compiler, workingDir, intent, planner.PinnedCriteria(workingDir, Ulid.New()));
        }

        private string Materialize(string fixtureDir)
        {
            var target = Path.Combine(_staging, Path.GetFileName(fixtureDir));
            foreach (var file in Directory.EnumerateFiles(fixtureDir, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(fixtureDir, file);
                var top = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
                if (top is "reference" or "bin" or "obj")
                {
                    continue;
                }
                var destination = Path.Combine(target, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(file, destination);
            }

            var marker = Path.Combine(target, "aqueen-fixture.json");
            File.WriteAllText(marker, File.ReadAllText(marker).Replace("{FIXTURE_ROOT}", fixtureDir.Replace('\\', '/'), StringComparison.Ordinal));
            return target;
        }

        internal static List<CorpusEntry> LoadCorpus()
        {
            var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Compiler", "adr0010-intent-corpus.json");
            var root = JsonNode.Parse(File.ReadAllText(path))!;
            return root["entries"]!.AsArray().Select(n => new CorpusEntry(
                Id: n!["id"]!.GetValue<string>(),
                Fixture: n["fixture"]?.GetValue<string>(),
                Intent: n["intent"]?.GetValue<string>(),
                Context: CompileContext.Default with
                {
                    Baseline = TestBaseline.FromExitCodes(n["baseline"]!.AsObject().ToDictionary(p => p.Key, p => p.Value!.GetValue<int>(), StringComparer.Ordinal)),
                },
                Draft: n["draft"]!.AsObject(),
                ExpectTriggers: n["expectTriggers"]!.AsArray().Select(t => Enum.Parse<AmbiguityTrigger>(t!.GetValue<string>(), ignoreCase: true)).ToArray()))
                .ToList();
        }

        internal static string FixturesRoot()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AQueenApp.slnx")))
            {
                dir = dir.Parent;
            }
            if (dir is null)
            {
                throw new InvalidOperationException("Could not locate repo root from test base directory.");
            }
            return Path.Combine(dir.FullName, "tests", "Fixtures");
        }

        internal sealed record CorpusEntry(
            string Id,
            string Fixture,
            string Intent,
            CompileContext Context,
            JsonObject Draft,
            AmbiguityTrigger[] ExpectTriggers);
    }
}

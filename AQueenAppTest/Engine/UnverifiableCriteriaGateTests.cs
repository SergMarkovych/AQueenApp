using System.Text.Json.Nodes;
using AQueen.App.Engine.Deliberation;
using AQueen.App.Engine.Repair;
using AQueen.Tests.Mocks;
using AQueen.Types.Configurations;
using AQueen.Types.Contracts;
using AQueen.Types.Ids;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    [TestClass]
    public class UnverifiableCriteriaGateTests
    {
        [TestMethod]
        public void PlannerContract_ForEveryRepoFixture_HasZeroUnverifiableUnflaggedCriteria()
        {
            var fixturesRoot = FixturesRoot();
            var fixtureDirs = FixtureWorkingDirs(fixturesRoot);
            Assert.IsTrue(fixtureDirs.Count >= 10, $"fixture discovery found only {fixtureDirs.Count} working dirs");
            var planner = new Planner(
                TimeProvider.System,
                [],
                null,
                null,
                new ReferenceTestsPolicy(Options.Create(new ReferenceTestsOptions { HoldoutRoots = [fixturesRoot] })),
                NullLogger<Planner>.Instance);
            var staging = Path.Combine(Path.GetTempPath(), "aqueen-gate-" + Guid.NewGuid().ToString("N"));

            try
            {
                var offenders = fixtureDirs
                    .SelectMany(dir => CriterionVerifiability
                        .UnverifiableUnflagged(planner.Plan("make the failing tests pass", Materialize(dir, staging), Ulid.New()).SuccessCriteria)
                        .Select(c => $"{Path.GetFileName(dir)}:{c.Id}"))
                    .ToList();

                Assert.AreEqual(0, offenders.Count, "Unverifiable-unflagged criteria emitted: " + string.Join(", ", offenders));
            }
            finally
            {
                if (Directory.Exists(staging))
                {
                    Directory.Delete(staging, recursive: true);
                }
            }
        }

        private static string Materialize(string fixtureDir, string staging)
        {
            var marker = Path.Combine(fixtureDir, "aqueen-fixture.json");
            if (!File.Exists(marker) || !File.ReadAllText(marker).Contains("{FIXTURE_ROOT}", StringComparison.Ordinal))
            {
                return fixtureDir;
            }

            var target = Path.Combine(staging, Path.GetFileName(fixtureDir));
            foreach (var file in Directory.EnumerateFiles(fixtureDir, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(fixtureDir, file);
                var top = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
                if (top is "reference" or "bin" or "obj")
                {
                    continue;
                }
                var destination = Path.Combine(target, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(destination));
                File.Copy(file, destination);
            }

            var json = File.ReadAllText(marker).Replace("{FIXTURE_ROOT}", fixtureDir.Replace('\\', '/'), StringComparison.Ordinal);
            File.WriteAllText(Path.Combine(target, "aqueen-fixture.json"), json);
            return target;
        }

        [TestMethod]
        public async Task CompiledOutcomes_AcrossDraftCorpus_HaveZeroUnverifiableUnflaggedCriteria()
        {
            var compiled = 0;
            var withheld = 0;
            var offenders = new List<string>();

            foreach (var (name, draft) in DraftCorpus())
            {
                var compiler = ContractCompilerTests.NewCompiler(
                    new FakeModelGateway(_ => ContractCompilerTests.CompileResponse(draft)),
                    maxAttempts: 1);

                var outcome = await ContractCompilerTests.CompileAsync(compiler, "fix the parser").ConfigureAwait(false);

                if (outcome is CompileOutcome.Compiled c)
                {
                    compiled++;
                    offenders.AddRange(CriterionVerifiability.UnverifiableUnflagged(c.Contract.SuccessCriteria).Select(x => $"{name}:{x.Id}"));
                }
                else
                {
                    withheld++;
                }
            }

            Assert.IsTrue(compiled > 0 && withheld > 0, $"corpus must exercise both paths (compiled={compiled}, withheld={withheld})");
            Assert.AreEqual(0, offenders.Count, "Compiler emitted unverifiable-unflagged criteria: " + string.Join(", ", offenders));
        }

        private static IEnumerable<(string Name, JsonObject Draft)> DraftCorpus()
        {
            var machine = ContractCompilerTests.Criterion("tests-pass", "dotnet test exits 0", ContractCompilerTests.ExitCodeCheck("dotnet test", 0));

            yield return ("machine-only", Draft(machine));
            yield return ("null-check", Draft(machine, new JsonObject { ["id"] = "x", ["description"] = "no check" }));
            yield return ("blank-command", Draft(machine, ContractCompilerTests.Criterion("blank", "blank command", ContractCompilerTests.ExitCodeCheck(" ", 0))));
            yield return ("prose-only", Draft(machine, new JsonObject { ["id"] = "p", ["description"] = "reads well", ["proseOnly"] = true }));
            yield return ("blank-glob", Draft(machine, ContractCompilerTests.Criterion("g", "blank glob", new JsonObject { ["kind"] = "fileUnchanged", ["glob"] = "" })));
        }

        private static JsonObject Draft(params JsonObject[] criteria)
        {
            var array = new JsonArray();
            foreach (var c in criteria)
            {
                array.Add(c.DeepClone());
            }
            return new JsonObject { ["goal"] = "fix the parser", ["successCriteria"] = array };
        }

        private static List<string> FixtureWorkingDirs(string fixturesRoot)
            => Directory.GetDirectories(fixturesRoot)
                .Where(d => Directory.EnumerateFiles(d, "*.csproj").Any())
                .Order(StringComparer.Ordinal)
                .ToList();

        private static string FixturesRoot()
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
    }
}

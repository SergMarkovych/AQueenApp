using System.Text.Json.Nodes;
using AQueen.App.Engine.Deliberation;
using AQueen.Tests.Mocks;
using AQueen.Types.Contracts;
using AQueen.Types.Ids;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    [TestClass]
    public class UnverifiableCriteriaGateTests
    {
        [TestMethod]
        public void PlannerContract_ForEveryRepoFixture_HasZeroUnverifiableUnflaggedCriteria()
        {
            var fixtureDirs = FixtureWorkingDirs();
            Assert.IsTrue(fixtureDirs.Count >= 10, $"fixture discovery found only {fixtureDirs.Count} working dirs");
            var planner = new Planner();

            var offenders = fixtureDirs
                .SelectMany(dir => CriterionVerifiability
                    .UnverifiableUnflagged(planner.Plan("make the failing tests pass", dir, Ulid.New()).SuccessCriteria)
                    .Select(c => $"{Path.GetFileName(dir)}:{c.Id}"))
                .ToList();

            Assert.AreEqual(0, offenders.Count, "Unverifiable-unflagged criteria emitted: " + string.Join(", ", offenders));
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

        private static List<string> FixtureWorkingDirs()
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
            return Directory.GetDirectories(Path.Combine(dir.FullName, "tests", "Fixtures"))
                .Where(d => Directory.EnumerateFiles(d, "*.csproj").Any())
                .Order(StringComparer.Ordinal)
                .ToList();
        }
    }
}

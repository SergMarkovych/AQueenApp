using System.Text.Json.Nodes;
using AQueen.App.Engine.Deliberation;
using AQueen.App.Engine.Runtime;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    [TestClass]
    public class WorkedExamplesTests
    {
        [TestMethod]
        public void WorkedExamples_AreExactlyABC()
        {
            CollectionAssert.AreEqual(new[] { "A", "B", "C" }, LoadExamples().Select(e => e["id"]!.GetValue<string>()).ToArray());
        }

        [TestMethod]
        [DataRow("A")]
        [DataRow("B")]
        [DataRow("C")]
        public async Task WorkedExample_IsReproducedFromItsIntent(string id)
        {
            var example = Example(id);
            var expected = example["expected"]!;

            var (contract, calls) = await CompileAsync(example, example["intent"]!.GetValue<string>(), example["drafts"]!.AsArray()).ConfigureAwait(false);

            Assert.AreEqual(Enum.Parse<RiskClass>(expected["riskClass"]!.GetValue<string>(), ignoreCase: true), contract.RiskClass);
            Assert.AreEqual(expected["modelCalls"]!.GetValue<int>(), calls);
            CollectionAssert.AreEqual(Strings(expected["criteria"]), ContractSemanticIdentity.CriterionSet(contract.SuccessCriteria).ToArray());
            CollectionAssert.AreEqual(
                Strings(expected["failureConditions"]),
                contract.FailureConditions.Select(f => ContractSemanticIdentity.CheckIdentity(f.Trigger)).Order(StringComparer.Ordinal).ToArray());
            Assert.AreEqual(expected["testEdits"]!.GetValue<string>(), TestEdits(contract));
        }

        [TestMethod]
        [DataRow("A")]
        [DataRow("B")]
        [DataRow("C")]
        public async Task WorkedExample_ParaphraseIsSemanticallyIdentical(string id)
        {
            var example = Example(id);
            var paraphrase = example["paraphrase"]!;

            var (original, _) = await CompileAsync(example, example["intent"]!.GetValue<string>(), example["drafts"]!.AsArray()).ConfigureAwait(false);
            var (rephrased, _) = await CompileAsync(example, paraphrase["intent"]!.GetValue<string>(), paraphrase["drafts"]!.AsArray()).ConfigureAwait(false);

            var differences = ContractSemanticIdentity.Differences(original, rephrased);
            Assert.AreEqual(0, differences.Count, string.Join("; ", differences));
        }

        [TestMethod]
        public void WorkedExamplesDoc_QuotesEveryIntentVerbatim()
        {
            var doc = File.ReadAllText(Path.Combine(Path.GetDirectoryName(Adr0010IntentCorpusTests.FixturesRoot())!, "..", "docs", "spec-v8", "01_spec", "06a_Intent_Compiler_Worked_Examples.md"));

            foreach (var example in LoadExamples())
            {
                StringAssert.Contains(doc, example["intent"]!.GetValue<string>());
                StringAssert.Contains(doc, example["paraphrase"]!["intent"]!.GetValue<string>());
                foreach (var identity in Strings(example["expected"]!["criteria"]))
                {
                    StringAssert.Contains(doc, identity);
                }
            }
        }

        private static async Task<(ExecutionContract Contract, int Calls)> CompileAsync(JsonNode example, string intent, JsonArray drafts)
        {
            var gateway = AmbiguityTriggerTests.Sequence(drafts.Select(d => d!.AsObject()).ToArray());
            var compiler = ContractCompilerTests.NewCompiler(gateway.Gateway);
            var workingDir = Path.Combine(Adr0010IntentCorpusTests.FixturesRoot(), example["fixture"]!.GetValue<string>());
            var context = CompileContext.Default with
            {
                Baseline = TestBaseline.FromExitCodes(example["baseline"]!.AsObject().ToDictionary(p => p.Key, p => p.Value!.GetValue<int>(), StringComparer.Ordinal)),
            };

            var outcome = await compiler.CompileAsync(intent, workingDir, Ulid.New(), null, context, CancellationToken.None).ConfigureAwait(false);

            Assert.IsInstanceOfType<CompileOutcome.Compiled>(outcome, $"{example["id"]}: {outcome}");
            return (((CompileOutcome.Compiled)outcome).Contract, gateway.Requests.Count);
        }

        private static string TestEdits(ExecutionContract contract)
        {
            var glob = contract.AllowedActions.Single(a => a.Kind == ActionKind.EditFile).Bounded.OfType<PathGlobBound>().Single().Pattern;
            var reachesNewTest = GlobMatcher.Matches("tests/__new_test__.cs", glob)
                && !contract.ForbiddenActions.Any(f => GlobMatcher.Matches("tests/__new_test__.cs", f.Pattern.GetProperty("pathGlob").GetString()!));
            return reachesNewTest ? "addOnly" : "frozen";
        }

        private static string[] Strings(JsonNode node) => node!.AsArray().Select(n => n!.GetValue<string>()).ToArray();

        private static JsonNode Example(string id) => LoadExamples().Single(e => e["id"]!.GetValue<string>() == id);

        private static List<JsonNode> LoadExamples()
        {
            var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Compiler", "worked-examples.json");
            return JsonNode.Parse(File.ReadAllText(path))!["examples"]!.AsArray().Select(n => n!).ToList();
        }
    }
}

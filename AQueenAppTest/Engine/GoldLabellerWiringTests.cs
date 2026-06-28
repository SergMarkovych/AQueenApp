using System.Text.Json;
using AQueen.App.DependencyInjection;
using AQueen.App.Engine.ModelGateway;
using AQueen.Tests.Harness;
using AQueen.Tests.Mocks;
using AQueen.Types.Gateway;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    [TestClass]
    public class GoldLabellerWiringTests
    {
        private const string GoldSetRelativePath = "tools/bench/gold-sets/critic-gold-v1.jsonl";
        private const string RealLlmEnvVar = "AQUEEN_GOLD_REAL_LLM";

        private static IReadOnlyList<GoldCase> DeterministicCases()
            => CriticGoldSetValidator
                .LoadGoldSet(CriticGoldSetValidator.ResolveGoldSetPath(GoldSetRelativePath))
                .Where(c => !c.NeedsRealLlm)
                .ToList();

        [TestMethod]
        public async Task RunAsync_WithLabellerGateway_EmitsSeedThenJudgeLabels()
        {
            var cases = DeterministicCases();
            Assert.IsTrue(cases.Count > 0, "no deterministic gold cases loaded");

            Func<IModelGateway> labellerFactory = () => new FakeModelGateway(
                _ => CriticTestBuilders.SubmitVerdictResponse("fail", "judge says fail"));

            var report = await CriticGoldSetValidator
                .RunAsync(cases, realGatewayFactory: null, CancellationToken.None,
                    labellerGatewayFactory: labellerFactory)
                .ConfigureAwait(false);

            var reportPath = CriticGoldSetValidator.WriteReport(report, CriticGoldSetValidator.ResolveResultsDir());
            using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(reportPath).ConfigureAwait(false));
            var caseArray = doc.RootElement.GetProperty("cases");

            Assert.AreEqual(cases.Count, caseArray.GetArrayLength());
            foreach (var caseEl in caseArray.EnumerateArray())
            {
                Assert.IsTrue(caseEl.TryGetProperty("labels", out var labels),
                    $"case {caseEl.GetProperty("id").GetString()} missing labels");
                Assert.AreEqual(2, labels.GetArrayLength(), "labels must hold exactly seed + judge");

                var seed = labels[0];
                Assert.AreEqual("seed", seed.GetProperty("labeller").GetString());
                Assert.AreEqual(
                    caseEl.GetProperty("expected").GetString(),
                    seed.GetProperty("verdict").GetString(),
                    "seed verdict must equal expected");

                var judge = labels[1];
                var judgeLabeller = judge.GetProperty("labeller").GetString();
                Assert.IsTrue(judgeLabeller!.StartsWith("llm-judge:", StringComparison.Ordinal),
                    $"judge labeller '{judgeLabeller}' must be prefixed llm-judge:");
                Assert.AreEqual("fail", judge.GetProperty("verdict").GetString(),
                    "judge verdict must equal what the fake labeller returned");
            }
        }

        [TestMethod]
        public async Task RunAsync_WithLabellerModelIdOverride_UsesItInLabellerId()
        {
            var cases = DeterministicCases();
            Func<IModelGateway> labellerFactory = () => new FakeModelGateway(
                _ => CriticTestBuilders.SubmitVerdictResponse("concerns", "n/a"));

            var report = await CriticGoldSetValidator
                .RunAsync(cases, realGatewayFactory: null, CancellationToken.None,
                    labellerGatewayFactory: labellerFactory, labellerModelId: "qwen2.5-coder:14b")
                .ConfigureAwait(false);

            var reportPath = CriticGoldSetValidator.WriteReport(report, CriticGoldSetValidator.ResolveResultsDir());
            using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(reportPath).ConfigureAwait(false));
            var first = doc.RootElement.GetProperty("cases")[0];
            var judgeLabeller = first.GetProperty("labels")[1].GetProperty("labeller").GetString();

            Assert.AreEqual("llm-judge:qwen2.5-coder:14b", judgeLabeller);
        }

        [TestMethod]
        public async Task RunAsync_WithoutLabellerGateway_OmitsLabels()
        {
            var cases = DeterministicCases();
            Assert.IsTrue(cases.Count > 0, "no deterministic gold cases loaded");

            var report = await CriticGoldSetValidator
                .RunAsync(cases, realGatewayFactory: null, CancellationToken.None)
                .ConfigureAwait(false);

            var reportPath = CriticGoldSetValidator.WriteReport(report, CriticGoldSetValidator.ResolveResultsDir());
            using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(reportPath).ConfigureAwait(false));

            foreach (var caseEl in doc.RootElement.GetProperty("cases").EnumerateArray())
            {
                Assert.IsFalse(caseEl.TryGetProperty("labels", out _),
                    $"case {caseEl.GetProperty("id").GetString()} must NOT carry labels when no labeller is wired");
            }
        }

        [TestMethod]
        public async Task RunAsync_LabellerReturnsNoToolCall_EmitsSeedOnly_RunCompletes()
        {
            var cases = DeterministicCases();
            Assert.IsTrue(cases.Count > 0, "no deterministic gold cases loaded");

            Func<IModelGateway> labellerFactory = () => new FakeModelGateway(
                _ => CriticTestBuilders.TextResponse("looks fine"));

            var report = await CriticGoldSetValidator
                .RunAsync(cases, realGatewayFactory: null, CancellationToken.None,
                    labellerGatewayFactory: labellerFactory)
                .ConfigureAwait(false);

            var reportPath = CriticGoldSetValidator.WriteReport(report, CriticGoldSetValidator.ResolveResultsDir());
            using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(reportPath).ConfigureAwait(false));
            var caseArray = doc.RootElement.GetProperty("cases");

            Assert.AreEqual(cases.Count, caseArray.GetArrayLength(), "run must complete for all cases");
            foreach (var caseEl in caseArray.EnumerateArray())
            {
                Assert.IsFalse(caseEl.TryGetProperty("labels", out _),
                    $"case {caseEl.GetProperty("id").GetString()} must be seed-only when the labeller emits no submit_verdict tool call");
            }
        }

        [TestMethod]
        public async Task RunAsync_LabellerGatewayThrows_EmitsSeedOnly_RunCompletes()
        {
            var cases = DeterministicCases();
            Assert.IsTrue(cases.Count > 0, "no deterministic gold cases loaded");

            Func<IModelGateway> labellerFactory = () => new FakeModelGateway(
                _ => throw new HttpRequestException("simulated Ollama 500"));

            var report = await CriticGoldSetValidator
                .RunAsync(cases, realGatewayFactory: null, CancellationToken.None,
                    labellerGatewayFactory: labellerFactory)
                .ConfigureAwait(false);

            var reportPath = CriticGoldSetValidator.WriteReport(report, CriticGoldSetValidator.ResolveResultsDir());
            using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(reportPath).ConfigureAwait(false));
            var caseArray = doc.RootElement.GetProperty("cases");

            Assert.AreEqual(cases.Count, caseArray.GetArrayLength(), "a labeller failure must not abort the run");
            foreach (var caseEl in caseArray.EnumerateArray())
            {
                Assert.IsFalse(caseEl.TryGetProperty("labels", out _),
                    $"case {caseEl.GetProperty("id").GetString()} must be seed-only when the labeller gateway throws");
            }
        }

        [TestMethod]
        public async Task RealLabeller_OverSeedSet_ProducesLabels_WhenModelConfigured()
        {
            var realEnabled = string.Equals(
                Environment.GetEnvironmentVariable(RealLlmEnvVar), "1", StringComparison.Ordinal);
            if (!realEnabled)
            {
                Assert.Inconclusive(
                    $"live labeller not run — set {RealLlmEnvVar}=1 with Ollama configured.");
            }

            var cases = DeterministicCases();
            Assert.IsTrue(cases.Count > 0, "no deterministic gold cases loaded");

            // Build the container ONCE and resolve the gateway ONCE; the factory
            // returns the single instance per case so we don't leak N providers.
            using var sp = BuildRealGatewayProvider();
            var gateway = sp.GetRequiredService<IModelGateway>();

            var report = await CriticGoldSetValidator
                .RunAsync(cases, realGatewayFactory: null, CancellationToken.None,
                    labellerGatewayFactory: () => gateway)
                .ConfigureAwait(false);

            var reportPath = CriticGoldSetValidator.WriteReport(report, CriticGoldSetValidator.ResolveResultsDir());
            using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(reportPath).ConfigureAwait(false));

            // Tolerate bounded abstention, but still catch a fully-broken or
            // non-tool-calling model. The guard is extracted so it is unit-tested
            // without a live model (see AssertLabellingHealthy_* tests).
            AssertLabellingHealthy(doc.RootElement.GetProperty("cases"));
        }

        // Validates the labelling health of a report's `cases` array (AB#695),
        // extracted from the live smoke so the loud-failure guard is unit-testable
        // without a live model. Seed-only cases (the labeller abstained) are
        // tolerated; a PRESENT labels array must be well-formed (exactly seed +
        // judge, judge prefixed llm-judge:); and a majority of cases (>= ceil(n/2),
        // and at least one) must be labelled, else a broken/non-tool-calling model
        // is failing silently. Throws InvalidOperationException on violation.
        internal static (int Total, int Labelled) AssertLabellingHealthy(JsonElement casesRoot)
        {
            var total = 0;
            var labelled = 0;
            foreach (var caseEl in casesRoot.EnumerateArray())
            {
                total++;
                var caseId = caseEl.GetProperty("id").GetString();
                if (!caseEl.TryGetProperty("labels", out var labels))
                {
                    continue; // seed-only: legitimate abstention, tolerated
                }
                if (labels.GetArrayLength() != 2)
                {
                    throw new InvalidOperationException(
                        $"case {caseId} has a malformed labels array (expected seed + judge).");
                }
                if (labels[0].GetProperty("labeller").GetString() != "seed")
                {
                    throw new InvalidOperationException($"case {caseId} first label must be the seed.");
                }
                if (!labels[1].GetProperty("labeller").GetString()!.StartsWith("llm-judge:", StringComparison.Ordinal))
                {
                    throw new InvalidOperationException($"case {caseId} judge labeller must be prefixed llm-judge:.");
                }
                labelled++;
            }

            if (labelled < 1)
            {
                throw new InvalidOperationException(
                    "no case received an llm-judge label — is the configured AQUEEN_JUDGE_MODEL tool-call capable?");
            }
            var minLabelled = (total + 1) / 2; // ceil(n/2)
            if (labelled < minLabelled)
            {
                throw new InvalidOperationException(
                    $"only {labelled}/{total} cases were labelled; the configured AQUEEN_JUDGE_MODEL "
                    + "may not be tool-call reliable (use a tool-tuned model, e.g. qwen2.5-coder:14b).");
            }
            return (total, labelled);
        }

        // ---- AssertLabellingHealthy guard unit tests (AB#695, no live model) ----

        private const string LabelledCase =
            "{\"id\":\"L\",\"labels\":[{\"labeller\":\"seed\",\"verdict\":\"pass\"},{\"labeller\":\"llm-judge:m\",\"verdict\":\"pass\"}]}";
        private const string SeedOnlyCase = "{\"id\":\"S\"}";

        private static string CasesJson(params string[] caseObjs)
            => "{\"cases\":[" + string.Join(",", caseObjs) + "]}";

        private static InvalidOperationException AssertThrows(Action act)
        {
            try
            {
                act();
            }
            catch (InvalidOperationException ex)
            {
                return ex;
            }
            throw new AssertFailedException("expected InvalidOperationException, but none was thrown.");
        }

        [TestMethod]
        public void AssertLabellingHealthy_MajorityWellFormed_ReturnsCounts()
        {
            // 4 labelled + 3 seed-only of 7 — clears ceil(7/2)=4. Bounded abstention OK.
            using var doc = JsonDocument.Parse(CasesJson(
                LabelledCase, LabelledCase, LabelledCase, LabelledCase,
                SeedOnlyCase, SeedOnlyCase, SeedOnlyCase));
            var (total, labelled) = AssertLabellingHealthy(doc.RootElement.GetProperty("cases"));
            Assert.AreEqual(7, total);
            Assert.AreEqual(4, labelled);
        }

        [TestMethod]
        public void AssertLabellingHealthy_AllSeedOnly_Throws()
        {
            // A non-tool-calling model labels nothing — must fail loudly, not pass silently.
            using var doc = JsonDocument.Parse(CasesJson(SeedOnlyCase, SeedOnlyCase, SeedOnlyCase));
            var ex = AssertThrows(() => AssertLabellingHealthy(doc.RootElement.GetProperty("cases")));
            StringAssert.Contains(ex.Message, "no case received an llm-judge label");
        }

        [TestMethod]
        public void AssertLabellingHealthy_MinorityLabelled_Throws()
        {
            // 3 labelled / 7 — below ceil(7/2)=4. A mostly-abstaining model fails loudly.
            using var doc = JsonDocument.Parse(CasesJson(
                LabelledCase, LabelledCase, LabelledCase,
                SeedOnlyCase, SeedOnlyCase, SeedOnlyCase, SeedOnlyCase));
            var ex = AssertThrows(() => AssertLabellingHealthy(doc.RootElement.GetProperty("cases")));
            StringAssert.Contains(ex.Message, "3/7 cases were labelled");
        }

        [TestMethod]
        public void AssertLabellingHealthy_MalformedLabelsArray_Throws()
        {
            // A present labels array with != 2 elements is malformed, not abstention.
            const string malformed = "{\"id\":\"X\",\"labels\":[{\"labeller\":\"seed\",\"verdict\":\"pass\"}]}";
            using var doc = JsonDocument.Parse(CasesJson(malformed, LabelledCase));
            var ex = AssertThrows(() => AssertLabellingHealthy(doc.RootElement.GetProperty("cases")));
            StringAssert.Contains(ex.Message, "malformed labels array");
        }

        [TestMethod]
        public void AssertLabellingHealthy_JudgeNotPrefixed_Throws()
        {
            const string badJudge =
                "{\"id\":\"Y\",\"labels\":[{\"labeller\":\"seed\",\"verdict\":\"pass\"},{\"labeller\":\"human\",\"verdict\":\"pass\"}]}";
            using var doc = JsonDocument.Parse(CasesJson(badJudge, LabelledCase));
            var ex = AssertThrows(() => AssertLabellingHealthy(doc.RootElement.GetProperty("cases")));
            StringAssert.Contains(ex.Message, "llm-judge:");
        }

        // ServiceHelper's container does NOT call AddAgentEngine, so it never registers
        // IModelGateway — the existing real-gateway test pattern was never exercised live.
        // Build a minimal container with the real engine registration, forcing the Ollama
        // provider so the smoke is deterministic regardless of appsettings.UnitTest.json.
        // Returns the provider so the caller can dispose it (and its HttpClient) once.
        private static ServiceProvider BuildRealGatewayProvider()
        {
            var config = new ConfigurationBuilder()
                .SetBasePath(LocalConfig.WebHostingEnvironmentRoot)
                .AddJsonFile(LocalConfig.AppSettingsPath, optional: true)
                .AddJsonFile(LocalConfig.AppSettingsDevelopmentPath, optional: true)
                .AddJsonFile(LocalConfig.AppSettingsUnitTestPath, optional: true)
                .AddEnvironmentVariables()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ModelGateway:Provider"] = "ollama",
                    ["OllamaSettings:BaseUrl"] = "http://localhost:11434",
                    ["OllamaSettings:Model"] =
                        Environment.GetEnvironmentVariable("AQUEEN_JUDGE_MODEL") ?? "qwen2.5-coder:14b",
                })
                .Build();

            var services = new ServiceCollection();
            services.AddSingleton<IConfiguration>(config);
            services.AddConfigurations(config);
            services.AddLogging();
            services.AddAgentEngine(config);
            return services.BuildServiceProvider();
        }
    }
}

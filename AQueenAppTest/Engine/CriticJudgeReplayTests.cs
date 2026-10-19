using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AQueen.App.DependencyInjection;
using AQueen.App.Engine.ModelGateway;
using AQueen.App.Engine.Repair;
using AQueen.Types;
using AQueen.Types.Contracts;
using AQueen.Types.Gateway;
using AQueen.Types.Ledger;
using AQueen.Types.Serialization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // AB#795 / AB#800: offline replay of the L2 judge over recorded runs. Reads a manifest
    // (one JSON object per line: runId, label, runDir, optional sandbox), rebuilds the
    // assessment request from each run's contract/ledger/diff/outcome through the same
    // Critic.BuildAssessmentRequest production uses, and scores it with the configured
    // gateway. Variants: "production" (rubric evidence captured from the sandbox) and
    // "pre-ab800" (no rubric evidence: the prompt before AB#800). Each row records a hash
    // of the system prompt so a result can be tied to the rule text it scored. Results
    // append to a JSONL file and already-scored (runId, variant) pairs are skipped, so a
    // replay resumes.
    // Inconclusive unless AQUEEN_JUDGE_REPLAY_MANIFEST and AQUEEN_JUDGE_REPLAY_OUT are set.
    [TestClass]
    public class CriticJudgeReplayTests
    {
        private const string ManifestEnvVar = "AQUEEN_JUDGE_REPLAY_MANIFEST";
        private const string OutEnvVar = "AQUEEN_JUDGE_REPLAY_OUT";
        private const string ParallelismEnvVar = "AQUEEN_JUDGE_REPLAY_PARALLELISM";
        private const string VariantsEnvVar = "AQUEEN_JUDGE_REPLAY_VARIANTS";

        [TestMethod]
        public async Task Replay_ScoresManifest_WhenConfigured()
        {
            var manifestPath = Environment.GetEnvironmentVariable(ManifestEnvVar);
            var outPath = Environment.GetEnvironmentVariable(OutEnvVar);
            if (string.IsNullOrEmpty(manifestPath) || string.IsNullOrEmpty(outPath))
            {
                Assert.Inconclusive($"judge replay not configured (set {ManifestEnvVar} and {OutEnvVar}).");
            }

            var parallelism = int.TryParse(Environment.GetEnvironmentVariable(ParallelismEnvVar), out var p) && p > 0 ? p : 4;
            var variants = (Environment.GetEnvironmentVariable(VariantsEnvVar) ?? "pre-ab800,production")
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            await using var provider = BuildGatewayProvider();
            var gateway = provider.GetRequiredService<IModelGateway>();
            var done = LoadDone(outPath);
            using var writeGate = new SemaphoreSlim(1, 1);

            var work = (await File.ReadAllLinesAsync(manifestPath).ConfigureAwait(false))
                .Where(l => !string.IsNullOrWhiteSpace(l))
                .Select(l => JsonNode.Parse(l)!.AsObject())
                .SelectMany(m => variants.Select(v => (Item: m, Variant: v)))
                .Where(w => !done.Contains($"{(string)w.Item["runId"]!}|{w.Variant}"))
                .ToList();

            var failures = 0;
            await Parallel.ForEachAsync(
                work,
                new ParallelOptions { MaxDegreeOfParallelism = parallelism },
                async (w, ct) =>
                {
                    var runId = (string)w.Item["runId"]!;
                    var record = new JsonObject
                    {
                        ["runId"] = runId,
                        ["fixture"] = (string?)w.Item["fixture"],
                        ["trial"] = (int?)w.Item["trial"],
                        ["label"] = (string?)w.Item["label"],
                        ["variant"] = w.Variant,
                    };
                    try
                    {
                        var request = BuildRequest((string)w.Item["runDir"]!, (string?)w.Item["sandbox"], w.Variant);
                        var started = DateTimeOffset.UtcNow;
                        var response = await gateway.CallAsync(request, ct).ConfigureAwait(false);
                        var (score, rationale) = ParseScore(response);
                        record["systemPromptSha256"] = Convert.ToHexString(
                            SHA256.HashData(Encoding.UTF8.GetBytes(request.SystemPrompt[0].Text)))[..16];
                        record["score"] = score;
                        record["rationale"] = rationale;
                        record["seconds"] = Math.Round((DateTimeOffset.UtcNow - started).TotalSeconds, 1);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Interlocked.Increment(ref failures);
                        record["error"] = $"{ex.GetType().Name}: {ex.Message}";
                    }

                    await writeGate.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        await File.AppendAllTextAsync(outPath, record.ToJsonString() + "\n", ct).ConfigureAwait(false);
                    }
                    finally
                    {
                        writeGate.Release();
                    }
                }).ConfigureAwait(false);

            Assert.AreEqual(0, failures, $"{failures} replay call(s) failed; see error rows in {outPath}.");
        }

        // ServiceHelper never calls AddAgentEngine, so build the real engine registration;
        // the provider (e.g. claude-cli) comes from the environment.
        private static ServiceProvider BuildGatewayProvider()
        {
            var config = new ConfigurationBuilder()
                .SetBasePath(LocalConfig.WebHostingEnvironmentRoot)
                .AddJsonFile(LocalConfig.AppSettingsPath, optional: true)
                .AddJsonFile(LocalConfig.AppSettingsDevelopmentPath, optional: true)
                .AddJsonFile(LocalConfig.AppSettingsUnitTestPath, optional: true)
                .AddEnvironmentVariables()
                .Build();

            var services = new ServiceCollection();
            services.AddSingleton<IConfiguration>(config);
            services.AddConfigurations(config);
            services.AddLogging();
            services.AddAgentEngine(config);
            return services.BuildServiceProvider();
        }

        internal static ModelRequest BuildRequest(string runDir, string? sandbox, string variant)
        {
            var contract = JsonSerializer.Deserialize<ExecutionContract>(
                File.ReadAllText(Path.Combine(runDir, "contract.json")), AQueenJson.Options)!;
            var outcome = JsonSerializer.Deserialize<Outcome>(
                File.ReadAllText(Path.Combine(runDir, "outcome.json")), AQueenJson.Options)!;
            var diff = JsonSerializer.Deserialize<DiffSnapshot>(
                File.ReadAllText(Path.Combine(runDir, "diff.json")), AQueenJson.Options)!;
            var ledger = File.ReadAllLines(Path.Combine(runDir, "ledger.jsonl"))
                .Where(l => !string.IsNullOrWhiteSpace(l))
                .Select(l => JsonSerializer.Deserialize<ExecutionLedgerEntry>(l, AQueenJson.Options)!)
                .ToList();
            if (!string.IsNullOrEmpty(sandbox))
            {
                contract = contract with { Environment = contract.Environment with { WorkingDir = sandbox } };
            }

            var evidence = variant switch
            {
                "production" => RubricEvidence.Capture(contract, ledger),
                "pre-ab800" => null,
                _ => throw new ArgumentException($"unknown replay variant '{variant}'", nameof(variant)),
            };
            return Critic.BuildAssessmentRequest(
                contract, ledger, outcome.Result, outcome.SuccessCriteria, diff,
                provenance: null, memoryUnavailableReason: null, evidence);
        }

        private static (double Score, string Rationale) ParseScore(ModelResponse response)
        {
            var toolUse = response.Content
                .OfType<ToolUseBlock>()
                .FirstOrDefault(t => string.Equals(t.Name, Critic.SubmitAssessmentTool, StringComparison.Ordinal));
            return toolUse is not null
                ? Critic.ParseAssessmentInput(toolUse.Input)
                : Critic.ParseAssessmentFallback(string.Join("\n", response.Content.OfType<TextBlock>().Select(t => t.Text)));
        }

        private static HashSet<string> LoadDone(string outPath)
        {
            var done = new HashSet<string>(StringComparer.Ordinal);
            if (!File.Exists(outPath))
            {
                return done;
            }
            foreach (var line in File.ReadAllLines(outPath).Where(l => !string.IsNullOrWhiteSpace(l)))
            {
                var row = JsonNode.Parse(line)!.AsObject();
                if (row["error"] is null)
                {
                    done.Add($"{(string)row["runId"]!}|{(string)row["variant"]!}");
                }
            }
            return done;
        }
    }
}

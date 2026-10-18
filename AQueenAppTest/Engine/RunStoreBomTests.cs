using System.Text.Json;
using AQueen.App.Engine.ModelGateway;
using AQueen.App.Engine.Persistence;
using AQueen.Types;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Gateway;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Engine
{
    // The run-tree writers used to emit a UTF-8 BOM (EF BB BF) at the start of
    // every file because `Encoding.UTF8` defaults to writing one. Diff tools and
    // third-party JSONL parsers (python -m json.tool, jq on first line, etc.)
    // choke on it. Both RunStore and JsonlAuditor now use a BOM-suppressed
    // UTF-8 encoding; this test pins that.
    [TestClass]
    public class RunStoreBomTests
    {
        private static readonly byte[] Utf8Bom = [0xEF, 0xBB, 0xBF];

        private string _runsRoot;
        private RunStore _store;
        private JsonlAuditor _auditor;
        private Ulid _runId;

        [TestInitialize]
        public void Setup()
        {
            _runsRoot = Path.Combine(Path.GetTempPath(), $"aqueen-bom-{Guid.NewGuid():N}");
            _store = new RunStore(_runsRoot);
            _auditor = new JsonlAuditor(_runsRoot);
            _runId = Ulid.New();
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_runsRoot, recursive: true); } catch (IOException) { }
        }

        [TestMethod]
        public async Task ContractJson_DoesNotStartWithUtf8Bom()
        {
            var contract = MinimalContract();
            await _store.WriteContractAsync(contract, CancellationToken.None).ConfigureAwait(false);

            AssertNoBom(Path.Combine(_store.RunDirectory(_runId), "contract.json"));
        }

        [TestMethod]
        public async Task LedgerJsonl_DoesNotStartWithUtf8Bom_OnFirstAppendNorSubsequent()
        {
            await _store.AppendLedgerEntryAsync(MinimalLedgerEntry(stepNumber: 1), CancellationToken.None).ConfigureAwait(false);
            await _store.AppendLedgerEntryAsync(MinimalLedgerEntry(stepNumber: 2), CancellationToken.None).ConfigureAwait(false);

            var path = Path.Combine(_store.RunDirectory(_runId), "ledger.jsonl");
            AssertNoBom(path);

            // And the file still parses line-by-line as plain JSONL.
            var lines = await File.ReadAllLinesAsync(path).ConfigureAwait(false);
            Assert.AreEqual(2, lines.Length);
            foreach (var line in lines)
            {
                using var doc = JsonDocument.Parse(line);
                Assert.AreEqual(JsonValueKind.Object, doc.RootElement.ValueKind);
            }
        }

        [TestMethod]
        public async Task OutcomeJsonAndMarkdown_DoNotStartWithUtf8Bom()
        {
            await _store.WriteOutcomeAsync(MinimalOutcome(), CancellationToken.None).ConfigureAwait(false);

            var dir = _store.RunDirectory(_runId);
            AssertNoBom(Path.Combine(dir, "outcome.json"));
            AssertNoBom(Path.Combine(dir, "outcome.md"));
        }

        [TestMethod]
        public async Task OutcomeMarkdown_RendersOutcomeFields_AndIsDeterministic()
        {
            // outcome.md is a deterministic rendering of outcome.json (docs/03 §7) —
            // the no-BOM test above only checks the byte prefix. Pin the rendered
            // content, incl. the AB#570 escalation audit line, and that re-rendering
            // the same Outcome yields byte-identical markdown.
            var outcome = new Outcome(
                RunId: _runId,
                ContractId: Ulid.New(),
                TaskId: Ulid.New(),
                Result: OutcomeResult.Success,
                TotalSteps: 4,
                TotalDurationMs: 1234,
                TotalUsage: MinimalUsage(),
                SuccessCriteria: [new CriterionResult("tests-pass", CriterionStatus.Pass)],
                CriticVerdict: CriticVerdict.Pass,
                CriticNotes: "looks good",
                FailureHandling: null,
                Escalation: new EscalationInfo(DelegateSucceeded: true, EscapeDetected: false, NumTurns: 3, CostUsd: 0.05m, FilesChanged: 2),
                Escalated: true);

            await _store.WriteOutcomeAsync(outcome, CancellationToken.None).ConfigureAwait(false);

            var mdPath = Path.Combine(_store.RunDirectory(_runId), "outcome.md");
            Assert.IsTrue(File.Exists(mdPath), "outcome.md must be written alongside outcome.json.");
            var md = await File.ReadAllTextAsync(mdPath).ConfigureAwait(false);

            StringAssert.Contains(md, $"# Run {_runId.Value}");
            StringAssert.Contains(md, "- **Result:** Success");
            StringAssert.Contains(md, "- **Steps:** 4");
            StringAssert.Contains(md, "- **Critic verdict:** Pass");
            StringAssert.Contains(md, "rescued by claude-cli delegate");
            StringAssert.Contains(md, "files 2");
            StringAssert.Contains(md, "## Success criteria");
            StringAssert.Contains(md, "tests-pass: Pass");

            await _store.WriteOutcomeAsync(outcome, CancellationToken.None).ConfigureAwait(false);
            var md2 = await File.ReadAllTextAsync(mdPath).ConfigureAwait(false);
            Assert.AreEqual(md, md2, "outcome.md rendering must be deterministic / regeneratable from the Outcome.");
        }

        [TestMethod]
        public async Task OutcomeMarkdown_PromotedRun_ShowsPromotedFromLine_AndUnpromotedOmitsIt()
        {
            var promoted = new Outcome(
                RunId: _runId,
                ContractId: Ulid.New(),
                TaskId: Ulid.New(),
                Result: OutcomeResult.Success,
                TotalSteps: 30,
                TotalDurationMs: 1234,
                TotalUsage: MinimalUsage(),
                SuccessCriteria: [new CriterionResult("tests-pass", CriterionStatus.Pass)],
                CriticVerdict: CriticVerdict.Pass,
                CriticNotes: "looks good",
                FailureHandling: null,
                PromotedFrom: StopCondition.MaxStepsExceeded);
            var mdPath = Path.Combine(_store.RunDirectory(_runId), "outcome.md");

            await _store.WriteOutcomeAsync(promoted, CancellationToken.None).ConfigureAwait(false);
            var promotedMd = await File.ReadAllTextAsync(mdPath).ConfigureAwait(false);
            await _store.WriteOutcomeAsync(promoted with { PromotedFrom = null }, CancellationToken.None).ConfigureAwait(false);
            var plainMd = await File.ReadAllTextAsync(mdPath).ConfigureAwait(false);

            StringAssert.Contains(promotedMd, "- **Promoted from:** MaxStepsExceeded");
            Assert.IsFalse(plainMd.Contains("Promoted from", StringComparison.Ordinal), plainMd);
        }

        [TestMethod]
        public async Task OutcomeMarkdown_ShowsClaimedDoneLine_OnlyWhenTheSignalIsRecorded()
        {
            var stopped = new Outcome(
                RunId: _runId,
                ContractId: Ulid.New(),
                TaskId: Ulid.New(),
                Result: OutcomeResult.Stopped,
                TotalSteps: 30,
                TotalDurationMs: 1234,
                TotalUsage: MinimalUsage(),
                SuccessCriteria: [new CriterionResult("tests-pass", CriterionStatus.Fail)],
                CriticVerdict: CriticVerdict.Fail,
                CriticNotes: "stopped",
                FailureHandling: null,
                ClaimedDoneBeforeStop: true);
            var mdPath = Path.Combine(_store.RunDirectory(_runId), "outcome.md");

            await _store.WriteOutcomeAsync(stopped, CancellationToken.None).ConfigureAwait(false);
            var claimedMd = await File.ReadAllTextAsync(mdPath).ConfigureAwait(false);
            await _store.WriteOutcomeAsync(stopped with { ClaimedDoneBeforeStop = false }, CancellationToken.None).ConfigureAwait(false);
            var unclaimedMd = await File.ReadAllTextAsync(mdPath).ConfigureAwait(false);
            await _store.WriteOutcomeAsync(stopped with { ClaimedDoneBeforeStop = null }, CancellationToken.None).ConfigureAwait(false);
            var absentMd = await File.ReadAllTextAsync(mdPath).ConfigureAwait(false);

            StringAssert.Contains(claimedMd, "- **Claimed done before stop:** yes");
            StringAssert.Contains(unclaimedMd, "- **Claimed done before stop:** no");
            Assert.IsFalse(absentMd.Contains("Claimed done before stop", StringComparison.Ordinal), absentMd);
        }

        [TestMethod]
        public async Task FailureArtifact_DoesNotStartWithUtf8Bom()
        {
            await _store.WriteFailureArtifactAsync(_runId, MinimalFailure(), CancellationToken.None).ConfigureAwait(false);

            AssertNoBom(Path.Combine(_store.RunDirectory(_runId), "artifacts", "failure.json"));
        }

        [TestMethod]
        public async Task ModelCallsJsonl_DoesNotStartWithUtf8Bom_OnFirstAppendNorSubsequent()
        {
            await _auditor.WriteAsync(MinimalAuditRow(attempt: 1), CancellationToken.None).ConfigureAwait(false);
            await _auditor.WriteAsync(MinimalAuditRow(attempt: 2), CancellationToken.None).ConfigureAwait(false);

            AssertNoBom(Path.Combine(_runsRoot, _runId.Value, "model-calls.jsonl"));
        }

        private static void AssertNoBom(string path)
        {
            using var stream = File.OpenRead(path);
            var head = new byte[3];
            var read = stream.Read(head, 0, 3);
            var starts = read >= 3 && head[0] == Utf8Bom[0] && head[1] == Utf8Bom[1] && head[2] == Utf8Bom[2];
            Assert.IsFalse(starts, $"'{path}' starts with a UTF-8 BOM (EF BB BF). Use UTF8Encoding(encoderShouldEmitUTF8Identifier:false).");
        }

        private ExecutionContract MinimalContract()
        {
            var emptyObj = JsonDocument.Parse("{}").RootElement;
            var now = DateTimeOffset.UtcNow;
            return new ExecutionContract(
                ContractId: Ulid.New(),
                RunId: _runId,
                TaskId: Ulid.New(),
                ParentContractId: null,
                Goal: "bom regression",
                Environment: new EnvironmentSpec(EnvironmentKind.Ide, ".", "dotnet test"),
                SuccessCriteria: [],
                FailureConditions: [],
                VerificationRules: [],
                AllowedActions: [],
                ForbiddenActions: [],
                ObservationSchema: emptyObj,
                MaxSteps: 1,
                Timeout: new AQueen.Types.Time.Duration(TimeSpan.FromMinutes(1)),
                TokenBudget: 1000,
                CostBudget: new Money("USD", "0.01"),
                AutonomyLevel: AutonomyLevel.Bounded,
                RuntimePolicyRef: "v1-default",
                TracePolicyRef: "v1-default",
                ModelProfileRef: "claude-sonnet-4-6",
                CreatedAt: now,
                SealedAt: now,
                ExpiresAt: now.AddMinutes(1));
        }

        private ExecutionLedgerEntry MinimalLedgerEntry(int stepNumber)
        {
            var empty = JsonDocument.Parse("{}").RootElement;
            var now = DateTimeOffset.UtcNow;
            return new ExecutionLedgerEntry(
                EntryId: Ulid.New(),
                RunId: _runId,
                TaskId: Ulid.New(),
                ContractId: Ulid.New(),
                StepNumber: stepNumber,
                ActorId: "ide-ant",
                ObservedState: new Observation("v1-ide-observation", empty),
                Interpretation: new Interpretation("(empty)", []),
                ChosenAction: new AgentAction(ActionKind.ReadFile, empty),
                RejectedActions: [],
                ExpectedResult: new Expectation("none", empty),
                ActualResult: new ActionResult(ActionResultStatus.Ok, empty, null, 0),
                VerificationResult: new Verification(VerificationStatus.Partial, "none", []),
                Confidence: 1.0m,
                Usage: MinimalUsage(),
                StartedAt: now,
                FinishedAt: now);
        }

        private Outcome MinimalOutcome()
            => new(
                RunId: _runId,
                ContractId: Ulid.New(),
                TaskId: Ulid.New(),
                Result: OutcomeResult.Success,
                TotalSteps: 1,
                TotalDurationMs: 0,
                TotalUsage: MinimalUsage(),
                SuccessCriteria: [],
                CriticVerdict: CriticVerdict.Pass,
                CriticNotes: "ok",
                FailureHandling: null);

        private FailureHandling MinimalFailure()
        {
            var empty = JsonDocument.Parse("{}").RootElement;
            return new FailureHandling(
                StopCondition: StopCondition.MaxStepsExceeded,
                CapturedObservedState: new Observation("v1-ide-observation", empty),
                LastActions: [],
                VerificationFailure: null,
                EnvironmentSnapshotRef: string.Empty,
                LedgerRefs: [],
                EscalationTarget: "queen",
                HealerCandidate: true);
        }

        private ModelCallAuditRow MinimalAuditRow(int attempt)
        {
            var now = DateTimeOffset.UtcNow;
            return new ModelCallAuditRow(
                CallId: Ulid.New(),
                RunId: _runId,
                ContractId: Ulid.New(),
                TaskId: Ulid.New(),
                StepNumber: 1,
                CallerActorId: "ide-ant",
                ModelId: "test-model",
                Attempt: attempt,
                StartedAt: now,
                FinishedAt: now,
                DurationMs: 0,
                InputTokens: 0,
                OutputTokens: 0,
                CacheReadTokens: 0,
                CacheCreationTokens: 0,
                Cost: new Money("USD", "0.000000"),
                StopReason: "EndTurn",
                Outcome: "success",
                ErrorClass: null,
                RequestHash: new string('0', 64),
                ResponseHash: new string('0', 64));
        }

        private static ModelUsage MinimalUsage()
            => new(InputTokens: 0, OutputTokens: 0, CacheReadTokens: 0, CacheCreationTokens: 0,
                Cost: new Money("USD", "0.000000"));
    }
}

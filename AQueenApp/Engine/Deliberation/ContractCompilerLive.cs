using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AQueen.App.BackgroundTasks;
using AQueen.App.Engine.Exceptions;
using AQueen.App.Engine.ModelGateway;
using AQueen.App.Engine.Persistence;
using AQueen.Types;
using AQueen.Types.Acceptance;
using AQueen.Types.Configurations;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Gateway;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using AQueen.Types.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AQueen.App.Engine.Deliberation;

// ADR-0022 Phase 4. Each compile round, each clarify answer and each step-0 ledger event is a
// journaled activity at step 0, so a resumed run replays its recorded outcomes and answers and
// never recompiles to a different contract. A round that faults or times out is refused
// (draft_invalid): nothing runs on a partial contract and nothing falls back to Planner.Plan.
// Planner is read only for the harness-pinned criteria and the risk floor the compiled
// contract may never drop below.
public sealed class ContractCompilerLive(
    IModelGateway gateway,
    Planner planner,
    RunStore runStore,
    IContentStore contentStore,
    IRunInputAwaiter inputAwaiter,
    IRunPhaseRecorder phaseRecorder,
    ICompilerRefusalNotifier refusalNotifier,
    IOptions<ContractCompilerOptions> options,
    ILogger<ContractCompiler> compilerLogger,
    ILogger<ContractCompilerLive> logger) : IContractCompilerLive
{
    internal const string RoundKind = "compile_round_";
    internal const string AnswerKind = "compile_answer_";
    internal const string LedgerKind = "compile_ledger_";
    internal const string RefusalNoticeKind = "compile_refusal_notice";

    private const string StatusCompiled = "compiled";
    private const string StatusClarify = "clarify";
    private const string StatusRefused = "refused";

    public async Task<ExecutionContract> CompileAsync(
        Ulid runId,
        string goal,
        string workingDir,
        DomainContext domain,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(goal);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDir);

        var settings = options.Value;
        var journal = await CompileJournal.LoadAsync(runStore, runId, ct).ConfigureAwait(false);
        var pinned = planner.PinnedCriteria(workingDir, runId);
        var floor = planner.Plan(goal, workingDir, runId, domain).RiskClass;
        var answers = new List<string>();

        for (var round = 0; ; round++)
        {
            var clarifyRounds = round;
            var intent = IntentWithClarifications(goal, answers);
            var (result, _) = await journal
                .RunAsync(RoundKind + clarifyRounds, token => CompileRoundAsync(runId, intent, workingDir, domain, pinned, clarifyRounds, floor, settings, token), ct)
                .ConfigureAwait(false);

            switch (result.Status)
            {
                case StatusCompiled:
                    // Re-applied on replay too: a journaled contract is held to the same floor.
                    var contract = RaiseToFloor(result.Contract, floor, runId);
                    await RecordOnceAsync(journal, clarifyRounds, token => AppendAsync(
                        Entry(runId, contract, ControlPlaneLedger.ContractCompiled, new JsonObject
                        {
                            ["intent_hash"] = result.IntentHash,
                            ["contract_ref"] = AcceptanceRefs.ContractRef(contract),
                            ["drafts"] = result.Drafts,
                            ["clarify_rounds"] = clarifyRounds,
                        }, VerificationStatus.Pass, "contract compiled"), token), ct).ConfigureAwait(false);
                    logger.LogInformation(
                        "Run {RunId} compiled its contract after {ClarifyRounds} clarify round(s) and {Drafts} draft(s); risk {RiskClass}.",
                        runId, clarifyRounds, result.Drafts, contract.RiskClass);
                    return contract;

                case StatusClarify:
                    var asked = clarifyRounds + 1;
                    await RecordOnceAsync(journal, clarifyRounds, async token =>
                    {
                        var questionsRef = await contentStore
                            .PutAsync(runId, JsonSerializer.SerializeToUtf8Bytes(result.Questions, AQueenJson.Options), token)
                            .ConfigureAwait(false);
                        await AppendAsync(Entry(runId, null, ControlPlaneLedger.ClarifyRequested, new JsonObject
                        {
                            ["questions_ref"] = questionsRef,
                            ["round"] = asked,
                            ["triggers"] = JsonSerializer.SerializeToNode(result.Triggers ?? [], AQueenJson.Options),
                        }, VerificationStatus.Partial, $"clarify round {asked} of {CompileContext.MaxClarifyRounds} sent to the owner"), token).ConfigureAwait(false);
                    }, ct).ConfigureAwait(false);
                    var (answer, _) = await journal
                        .RunAsync(AnswerKind + asked, token => AwaitAnswerAsync(runId, ClarifyMessage(runId, result.Questions, asked), asked, settings.ClarifyTimeout, token), ct)
                        .ConfigureAwait(false);
                    answers.Add(answer);
                    continue;

                case StatusRefused:
                    var code = result.RefusalCode ?? CompileRefusalCode.DraftInvalid;
                    var detail = string.IsNullOrWhiteSpace(result.RefusalDetail) ? "refused" : result.RefusalDetail;
                    await RecordOnceAsync(journal, clarifyRounds, token => AppendAsync(
                        Entry(runId, null, ControlPlaneLedger.ContractRefused, new JsonObject
                        {
                            ["reason_code"] = ContractRefusedException.WireName(code),
                            ["detail"] = detail,
                            ["intent_hash"] = result.IntentHash,
                            ["drafts"] = result.Drafts,
                            ["clarify_rounds"] = clarifyRounds,
                        }, VerificationStatus.Fail, $"refused: {ContractRefusedException.WireName(code)}"), token), ct).ConfigureAwait(false);
                    if (code == CompileRefusalCode.GovernanceWeakening)
                    {
                        await journal
                            .RunAsync(RefusalNoticeKind, token => refusalNotifier.NotifyRefusalAsync(runId.ToString(), code, detail, token), ct)
                            .ConfigureAwait(false);
                    }
                    logger.LogWarning("Run {RunId} was refused by the compiler: {ReasonCode}.", runId, ContractRefusedException.WireName(code));
                    throw new ContractRefusedException(code, detail);

                default:
                    throw new InvalidOperationException($"journaled compile round {clarifyRounds} of run {runId} has status '{result.Status}', which is outside the ADR-0022 catalogue");
            }
        }
    }

    internal static string IntentWithClarifications(string goal, IReadOnlyList<string> answers)
    {
        if (answers.Count == 0)
        {
            return goal;
        }

        // Only the owner's answers join the intent: the compiler's own questions quote
        // deliverables and criterion text, and would re-trigger the deterministic lexicons.
        var sb = new StringBuilder(goal).Append("\n\nClarifications from the owner:\n");
        for (var i = 0; i < answers.Count; i++)
        {
            sb.Append("Answer to round ").Append((i + 1).ToString(CultureInfo.InvariantCulture)).Append(": ").Append(answers[i]).Append('\n');
        }
        return sb.ToString();
    }

    internal static string ClarifyMessage(Ulid runId, IReadOnlyList<string> questions, int round)
    {
        var sb = new StringBuilder()
            .Append("Run ").Append(runId.ToString()).Append(" needs answers before it starts (round ")
            .Append(round.ToString(CultureInfo.InvariantCulture)).Append(" of ")
            .Append(CompileContext.MaxClarifyRounds.ToString(CultureInfo.InvariantCulture)).Append("):\n");
        for (var i = 0; i < questions.Count; i++)
        {
            sb.Append((i + 1).ToString(CultureInfo.InvariantCulture)).Append(". ").Append(questions[i]).Append('\n');
        }
        return sb.Append("Answer all of them in one reply.").ToString();
    }

    private async Task<CompileRound> CompileRoundAsync(
        Ulid runId,
        string intent,
        string workingDir,
        DomainContext domain,
        IReadOnlyList<SuccessCriterion> pinned,
        int clarifyRounds,
        RiskClass floor,
        ContractCompilerOptions settings,
        CancellationToken ct)
    {
        var counting = new DraftCountingGateway(gateway);
        var compiler = new ContractCompiler(counting, planner, options, compilerLogger);
        var context = new CompileContext { PinnedCriteria = pinned, ClarifyRounds = clarifyRounds };
        CompileOutcome outcome;
        try
        {
            outcome = await ContractCompilerShadow
                .CompileWithinAsync(token => compiler.CompileAsync(intent, workingDir, runId, domain, context, token), settings.CompileTimeout, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (TimeoutException)
        {
            logger.LogError("The compiler did not finish round {Round} of run {RunId} within {TimeoutSeconds}s; refusing.", clarifyRounds, runId, settings.CompileTimeoutSeconds);
            outcome = new CompileOutcome.Refused(
                CompileRefusalCode.DraftInvalid,
                $"the compiler did not finish within {settings.CompileTimeoutSeconds.ToString(CultureInfo.InvariantCulture)}s; a run never starts on a partial contract");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The compiler failed on round {Round} of run {RunId}; refusing.", clarifyRounds, runId);
            outcome = new CompileOutcome.Refused(
                CompileRefusalCode.DraftInvalid,
                $"the compiler failed ({ex.GetType().Name}); a run never starts on a partial contract");
        }

        return Describe(outcome, clarifyRounds, floor, counting.Calls, AcceptanceRefs.ContentRef(intent), runId);
    }

    private CompileRound Describe(CompileOutcome outcome, int clarifyRounds, RiskClass floor, int drafts, string intentHash, Ulid runId)
    {
        switch (outcome)
        {
            case CompileOutcome.Compiled compiled:
                return new CompileRound
                {
                    Status = StatusCompiled,
                    Contract = RaiseToFloor(compiled.Contract, floor, runId),
                    Drafts = drafts,
                    IntentHash = intentHash,
                };

            case CompileOutcome.Clarify clarify when clarifyRounds >= CompileContext.MaxClarifyRounds:
                return Refused(
                    CompileRefusalCode.AmbiguityUnresolved,
                    $"ambiguity still unresolved after {clarifyRounds.ToString(CultureInfo.InvariantCulture)} clarify round(s): {string.Join(" ", clarify.Questions)}",
                    drafts,
                    intentHash);

            case CompileOutcome.Clarify clarify:
                return new CompileRound
                {
                    Status = StatusClarify,
                    Questions = clarify.Questions,
                    Triggers = clarify.Triggers,
                    Drafts = drafts,
                    IntentHash = intentHash,
                };

            case CompileOutcome.Refused refused:
                return Refused(refused.Code, refused.Detail, drafts, intentHash);

            default:
                return Refused(CompileRefusalCode.DraftInvalid, $"compile outcome {outcome?.GetType().Name ?? "null"} is outside the ADR-0022 catalogue", drafts, intentHash);
        }
    }

    // ADR-0022 §5: effective risk never drops below the Planner's floor. The compiler already
    // computes max(floor, proposal); this is the independent check at the point of use.
    internal ExecutionContract RaiseToFloor(ExecutionContract contract, RiskClass floor, Ulid runId)
    {
        if (RiskFloor.Rank(contract.RiskClass) >= RiskFloor.Rank(floor))
        {
            return contract;
        }

        logger.LogWarning(
            "The compiled contract for run {RunId} carried risk {RiskClass} below the Planner floor {FloorRisk}; raised to the floor.",
            runId, contract.RiskClass, floor);
        return contract with { RiskClass = floor };
    }

    private static CompileRound Refused(CompileRefusalCode code, string detail, int drafts, string intentHash) => new()
    {
        Status = StatusRefused,
        RefusalCode = code,
        RefusalDetail = detail,
        Drafts = drafts,
        IntentHash = intentHash,
    };

    private async Task<string> AwaitAnswerAsync(Ulid runId, string message, int round, TimeSpan timeout, CancellationToken ct)
    {
        var since = DateTimeOffset.UtcNow;
        var waited = Stopwatch.StartNew();
        phaseRecorder.BeginOwnerWait(runId, since, since + timeout);
        try
        {
            return await inputAwaiter.AwaitAnswerAsync(runId.ToString(), message, timeout, ct).ConfigureAwait(false);
        }
        catch (TimeoutException ex)
        {
            logger.LogInformation("Run {RunId} got no answer to clarify round {Round}; it stops without a guessed answer.", runId, round);
            throw new ClarifyTimedOutException(round, ex);
        }
        finally
        {
            phaseRecorder.EndOwnerWait(runId, waited.Elapsed);
        }
    }

    private static async Task RecordOnceAsync(CompileJournal journal, int round, Func<CancellationToken, Task> append, CancellationToken ct)
        => await journal.RunAsync(LedgerKind + round, async token =>
        {
            await append(token).ConfigureAwait(false);
            return true;
        }, ct).ConfigureAwait(false);

    private Task AppendAsync(ExecutionLedgerEntry entry, CancellationToken ct) => runStore.AppendLedgerEntryAsync(entry, ct);

    private static ExecutionLedgerEntry Entry(Ulid runId, ExecutionContract contract, string eventName, JsonObject payload, VerificationStatus status, string summary)
    {
        payload["event"] = eventName;
        var element = JsonSerializer.SerializeToElement(payload);
        var now = DateTimeOffset.UtcNow;
        return new ExecutionLedgerEntry(
            EntryId: Ulid.New(),
            RunId: runId,
            TaskId: contract?.TaskId ?? Ulid.Empty,
            ContractId: contract?.ContractId ?? Ulid.Empty,
            StepNumber: ControlPlaneLedger.StepNumber,
            ActorId: ControlPlaneLedger.CompilerActorId,
            ObservedState: new Observation(eventName, element),
            Interpretation: new Interpretation(summary, []),
            ChosenAction: new AgentAction(ActionKind.AskOwner, element),
            RejectedActions: [],
            ExpectedResult: new Expectation(eventName, element),
            ActualResult: new ActionResult(ActionResultStatus.Ok, element, null, 0),
            VerificationResult: new Verification(status, summary, []),
            Confidence: 1m,
            Usage: new ModelUsage(0, 0, 0, 0, new Money("USD", "0.000000")),
            StartedAt: now,
            FinishedAt: now);
    }

    // The round's journaled result. Status is one of compiled / clarify / refused.
    internal sealed record CompileRound
    {
        public string Status { get; init; }

        public ExecutionContract Contract { get; init; }

        public IReadOnlyList<string> Questions { get; init; }

        public IReadOnlyList<AmbiguityTrigger> Triggers { get; init; }

        public CompileRefusalCode? RefusalCode { get; init; }

        public string RefusalDetail { get; init; }

        public int Drafts { get; init; }

        public string IntentHash { get; init; }
    }

    private sealed class DraftCountingGateway(IModelGateway inner) : IModelGateway
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public Task<ModelResponse> CallAsync(ModelRequest request, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            return inner.CallAsync(request, ct);
        }
    }

    // Replay-or-execute over journal.jsonl at step 0, the same contract as IdeAnt's journal:
    // a present key is returned without running the activity; otherwise the activity runs and
    // its result is appended after it completed. An activity that throws is not journaled.
    private sealed class CompileJournal
    {
        private readonly RunStore _runStore;
        private readonly Ulid _runId;
        private readonly Dictionary<string, string> _replay;

        private CompileJournal(RunStore runStore, Ulid runId, Dictionary<string, string> replay)
        {
            _runStore = runStore;
            _runId = runId;
            _replay = replay;
        }

        public static async Task<CompileJournal> LoadAsync(RunStore runStore, Ulid runId, CancellationToken ct)
        {
            var entries = await runStore.ReadJournalAsync(runId, ct).ConfigureAwait(false);
            var replay = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var entry in entries.Where(e => e.StepNumber == ControlPlaneLedger.StepNumber && e.Kind.StartsWith("compile_", StringComparison.Ordinal)))
            {
                replay[entry.Kind] = entry.ResultJson;
            }
            return new CompileJournal(runStore, runId, replay);
        }

        public async Task<(T Value, bool Replayed)> RunAsync<T>(string kind, Func<CancellationToken, Task<T>> activity, CancellationToken ct)
        {
            if (_replay.TryGetValue(kind, out var json))
            {
                var replayed = JsonSerializer.Deserialize<T>(json, AQueenJson.Options)
                    ?? throw new InvalidOperationException($"journal entry '{kind}' of run {_runId} deserialized to null.");
                return (replayed, true);
            }

            var value = await activity(ct).ConfigureAwait(false);
            var result = JsonSerializer.Serialize(value, AQueenJson.Options);
            await _runStore
                .AppendActivityAsync(new ActivityJournalEntry(_runId, ControlPlaneLedger.StepNumber, kind, result, DateTimeOffset.UtcNow), ct)
                .ConfigureAwait(false);
            _replay[kind] = result;
            return (value, false);
        }
    }
}

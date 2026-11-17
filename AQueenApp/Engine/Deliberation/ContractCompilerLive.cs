using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AQueen.App.BackgroundTasks;
using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.Exceptions;
using AQueen.App.Engine.ModelGateway;
using AQueen.App.Engine.Persistence;
using AQueen.App.Engine.Runtime;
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
    IRunStartBaseline runStartBaseline,
    Func<IRunTaskKindSource> taskKinds,
    IOptions<FeatureTasksOptions> featureTasks,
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
        bool replayOnly,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(goal);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDir);

        var settings = options.Value;
        var journal = await CompileJournal.LoadAsync(runStore, runId, ct).ConfigureAwait(false);
        var pinned = planner.PinnedCriteria(workingDir, runId);
        var plan = planner.Plan(goal, workingDir, runId, domain);
        var floor = plan.RiskClass;
        RunStartBaseline baseline = null;
        var answers = new List<string>();

        for (var round = 0; ; round++)
        {
            var clarifyRounds = round;
            var intent = IntentWithClarifications(goal, answers);

            if (replayOnly && !journal.Contains(RoundKind + clarifyRounds))
            {
                await RefuseReplayOnlyAsync(runId, clarifyRounds, $"compile round {clarifyRounds} has no journaled result", ct).ConfigureAwait(false);
            }

            // A fault-derived refusal is not journaled, so a resumed run compiles again.
            var (result, replayed) = await journal
                .RunAsync(
                    RoundKind + clarifyRounds,
                    async token =>
                    {
                        // A fresh round after an answered clarify captures again: the owner may
                        // have added the test the answer names.
                        if (baseline is null || baseline.Point != clarifyRounds)
                        {
                            baseline = await CaptureBaselineAsync(runId, plan, workingDir, clarifyRounds, token).ConfigureAwait(false);
                        }
                        return await CompileRoundAsync(runId, intent, workingDir, domain, pinned, clarifyRounds, floor, baseline, settings, token).ConfigureAwait(false);
                    },
                    ct,
                    journalIf: r => !r.Fault)
                .ConfigureAwait(false);

            switch (result.Status)
            {
                case StatusCompiled:
                    // Re-applied on replay too: a journaled contract is held to the same floor.
                    var contract = RaiseToFloor(result.Contract, floor, runId);
                    var contractRef = AcceptanceRefs.ContractRef(contract);
                    if (replayed)
                    {
                        // The journal is unsigned and writable by run code: a journaled contract runs
                        // only when a signed contract.compiled event on this run's chain names it.
                        await RequireLedgerBackingAsync(runId, ControlPlaneLedger.ContractCompiled, "contract_ref", contractRef, null, clarifyRounds, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        await AppendAsync(Entry(runId, contract, ControlPlaneLedger.ContractCompiled, new JsonObject
                        {
                            ["intent_hash"] = result.IntentHash,
                            ["contract_ref"] = contractRef,
                            ["drafts"] = result.Drafts,
                            ["clarify_rounds"] = clarifyRounds,
                        }, VerificationStatus.Pass, "contract compiled"), ct).ConfigureAwait(false);
                    }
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

                    if (replayOnly && !journal.Contains(AnswerKind + asked))
                    {
                        await RefuseReplayOnlyAsync(runId, clarifyRounds, $"clarify round {asked} has no journaled answer", ct).ConfigureAwait(false);
                    }

                    // The answer's ledger event (with its origin) is written before the journal
                    // entry, so a journaled answer the ledger does not back is a forgery.
                    var (answer, answerReplayed) = await journal
                        .RunAsync(AnswerKind + asked, async token =>
                        {
                            var owner = await AwaitAnswerAsync(runId, ClarifyMessage(runId, result.Questions, asked), asked, settings.ClarifyTimeout, token).ConfigureAwait(false);
                            await AppendAsync(Entry(runId, null, ControlPlaneLedger.ClarifyAnswered, new JsonObject
                            {
                                ["round"] = asked,
                                ["answer_hash"] = AcceptanceRefs.ContentRef(owner.Text ?? string.Empty),
                                ["channel"] = owner.Origin?.ChannelId,
                                ["inbound_message_id"] = owner.Origin?.InboundMessageId,
                            }, VerificationStatus.Pass, $"clarify round {asked} answered from the owner channel"), token).ConfigureAwait(false);
                            return owner.Text;
                        }, ct)
                        .ConfigureAwait(false);
                    if (answerReplayed)
                    {
                        await RequireLedgerBackingAsync(runId, ControlPlaneLedger.ClarifyAnswered, "answer_hash", AcceptanceRefs.ContentRef(answer ?? string.Empty), asked, clarifyRounds, ct).ConfigureAwait(false);
                    }
                    answers.Add(answer);
                    continue;

                case StatusRefused:
                    var code = result.RefusalCode ?? CompileRefusalCode.DraftInvalid;
                    var detail = string.IsNullOrWhiteSpace(result.RefusalDetail) ? "refused" : result.RefusalDetail;
                    Func<CancellationToken, Task> appendRefusal = token => AppendAsync(
                        Entry(runId, null, ControlPlaneLedger.ContractRefused, new JsonObject
                        {
                            ["reason_code"] = ContractRefusedException.WireName(code),
                            ["detail"] = detail,
                            ["intent_hash"] = result.IntentHash,
                            ["drafts"] = result.Drafts,
                            ["clarify_rounds"] = clarifyRounds,
                        }, VerificationStatus.Fail, $"refused: {ContractRefusedException.WireName(code)}"), token);
                    if (result.Fault)
                    {
                        // Not journaled, like the round: a retry may compile this round after all.
                        await appendRefusal(ct).ConfigureAwait(false);
                    }
                    else
                    {
                        await RecordOnceAsync(journal, clarifyRounds, appendRefusal, ct).ConfigureAwait(false);
                    }
                    if (result.DraftCriteria is { Count: > 0 } drafted)
                    {
                        await journal.RunAsync(CompileRecords.RefusedDraftKind, _ => Task.FromResult(drafted), ct).ConfigureAwait(false);
                    }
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

    // A replayed compile record (contract or answer) must be named by a signed control-plane
    // event of this run on a chain that verifies end to end, or the run is refused draft_invalid
    // and nothing executes. Covers a kill between the journal write and the ledger append too.
    private async Task RequireLedgerBackingAsync(Ulid runId, string eventName, string field, string expected, int? round, int clarifyRounds, CancellationToken ct)
    {
        var reason = await UnbackedReasonAsync(runId, eventName, field, expected, round, ct).ConfigureAwait(false);
        if (reason is null)
        {
            return;
        }

        var detail = $"compile_replay_unverified: {reason}; the run never executes an unverified compile record";
        logger.LogError("Run {RunId} replayed a compile record the ledger does not back ({Reason}); refusing.", runId, reason);
        await AppendAsync(Entry(runId, null, ControlPlaneLedger.ContractRefused, new JsonObject
        {
            ["reason_code"] = ContractRefusedException.WireName(CompileRefusalCode.DraftInvalid),
            ["detail"] = detail,
            ["clarify_rounds"] = clarifyRounds,
        }, VerificationStatus.Fail, "refused: draft_invalid"), ct).ConfigureAwait(false);
        throw new ContractRefusedException(CompileRefusalCode.DraftInvalid, detail);
    }

    // ContractCompiler:Mode=Off is the kill switch: a run pinned to its verified compiled
    // contract may replay it, but nothing is compiled or asked afresh.
    private async Task RefuseReplayOnlyAsync(Ulid runId, int clarifyRounds, string reason, CancellationToken ct)
    {
        var detail = $"compile_replay_only: ContractCompiler:Mode is not Live and {reason}; nothing is compiled or asked afresh";
        logger.LogError("Run {RunId} needs a fresh compile step while ContractCompiler:Mode is not Live ({Reason}); refusing.", runId, reason);
        await AppendAsync(Entry(runId, null, ControlPlaneLedger.ContractRefused, new JsonObject
        {
            ["reason_code"] = ContractRefusedException.WireName(CompileRefusalCode.DraftInvalid),
            ["detail"] = detail,
            ["clarify_rounds"] = clarifyRounds,
        }, VerificationStatus.Fail, "refused: draft_invalid"), ct).ConfigureAwait(false);
        throw new ContractRefusedException(CompileRefusalCode.DraftInvalid, detail);
    }

    private async Task<string> UnbackedReasonAsync(Ulid runId, string eventName, string field, string expected, int? round, CancellationToken ct)
    {
        if (!runStore.HasLedgerSigner)
        {
            return "the ledger is not signed, so the journal cannot be checked against it";
        }

        IReadOnlyList<ExecutionLedgerEntry> ledger;
        try
        {
            ledger = await runStore.ReadLedgerAsync(runId, ct).ConfigureAwait(false);
        }
        catch (LedgerChainVerificationException)
        {
            return "the ledger failed its chain check";
        }

        if (ledger.Any(e => e.EntryHmac is null))
        {
            return "the ledger has unsigned entries";
        }

        var backed = ledger.Any(e =>
            ControlPlaneLedger.IsControlPlane(e)
            && e.RunId.Equals(runId)
            && string.Equals(e.ObservedState?.SchemaRef, eventName, StringComparison.Ordinal)
            && string.Equals(PayloadString(e, field), expected, StringComparison.Ordinal)
            && (round is null || PayloadInt(e, "round") == round));
        return backed ? null : $"no signed {eventName} event on the ledger names it";
    }

    private static string PayloadString(ExecutionLedgerEntry entry, string field)
        => entry.ObservedState?.Payload is { ValueKind: JsonValueKind.Object } payload
            && payload.TryGetProperty(field, out var value)
            && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;

    private static int? PayloadInt(ExecutionLedgerEntry entry, string field)
        => entry.ObservedState?.Payload is { ValueKind: JsonValueKind.Object } payload
            && payload.TryGetProperty(field, out var value)
            && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt32(out var number)
                ? number
                : null;

    // AB#766 (ADR-0022 Phase 5 precondition): the run-start test baseline, captured before each
    // fresh round (point = its clarify round) and journaled, so IdeAnt's initial verify replays
    // the last capture and never runs the tests again. A capture that cannot be read is
    // Unavailable (fail closed: trigger 1 then asks), never an empty green baseline. The listing
    // fills KnownTests as before.
    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "A baseline that cannot be captured fails closed in the compiler (trigger 1 asks); it must not fail the run here.")]
    private async Task<RunStartBaseline> CaptureBaselineAsync(Ulid runId, ExecutionContract plan, string workingDir, int point, CancellationToken ct)
    {
        var testCommand = plan.Environment?.TestCommand;
        if (string.IsNullOrWhiteSpace(testCommand))
        {
            logger.LogWarning("Run {RunId} has no test command, so its run-start test baseline cannot be captured.", runId);
            return RunStartBaseline.Unavailable(testCommand, "no test command") with { Point = point };
        }

        RunStartBaseline baseline;
        try
        {
            // No contract exists yet: the commands come from the test command and the run_tests
            // bound, which the compiled contract shares with the Planner's scaffold.
            baseline = await runStartBaseline
                .CaptureAsync(runId, testCommand, TriviallyTrueCriteria.RunTestsCommands(plan), workingDir, point, listTests: true, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (JournalVerificationException)
        {
            // AB#849: an untrusted journal fails the run; it is not an unavailable baseline.
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Capturing the run-start test baseline of run {RunId} failed; trigger 1 fails closed and --filter criteria are repair-class.", runId);
            return RunStartBaseline.Unavailable(testCommand, ex.GetType().Name) with { Point = point };
        }

        if (!baseline.Captured)
        {
            logger.LogWarning("The run-start test baseline of run {RunId} was not captured ({Failure}); trigger 1 fails closed.", runId, baseline.Failure);
        }
        return baseline;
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
        RunStartBaseline baseline,
        ContractCompilerOptions settings,
        CancellationToken ct)
    {
        var counting = new DraftCountingGateway(gateway);
        var compiler = new ContractCompiler(counting, planner, options, compilerLogger);
        var context = new CompileContext
        {
            PinnedCriteria = pinned,
            ClarifyRounds = clarifyRounds,
            KnownTests = baseline.TestIds,
            KnownTestsUnavailable = !baseline.TestsListed,
            Baseline = baseline.ToTestBaseline(),
            BaselineUnavailable = !baseline.Captured,
            NoTestsAtStart = baseline.NoTestsAtStart,
        };
        var intentHash = AcceptanceRefs.ContentRef(intent);
        CompileOutcome outcome;
        try
        {
            // Inside the try: a run-index fault is the compiler-failed refusal, like any other.
            var kinded = context with { TaskKind = CompileTaskKind(runId) };
            outcome = await ContractCompilerShadow
                .WithinAsync(token => compiler.CompileAsync(intent, workingDir, runId, domain, kinded, token), settings.CompileTimeout, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (TimeoutException ex)
        {
            logger.LogError("The compiler did not finish round {Round} of run {RunId} within {TimeoutSeconds}s; refusing.", clarifyRounds, runId, settings.CompileTimeoutSeconds);
            return Fault(ex, $"the compiler did not finish within {settings.CompileTimeoutSeconds.ToString(CultureInfo.InvariantCulture)}s; a run never starts on a partial contract", counting.Calls, intentHash);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The compiler failed on round {Round} of run {RunId}; refusing.", clarifyRounds, runId);
            return Fault(ex, "the compiler failed; a run never starts on a partial contract", counting.Calls, intentHash);
        }

        var described = Describe(outcome, clarifyRounds, floor, counting.Calls, intentHash, runId);
        return described.Status == StatusRefused ? described with { DraftCriteria = CompileRecords.DraftedCriteria(counting.LastResponse) } : described;
    }

    // AB#904 (ADR-0025): the kind the run was started with, read from the same task-kind source
    // as the test-edit policy and IdeAnt's seal. The flag is read first, so a flag-off compile
    // never resolves the source and compiles as FixBug, exactly as before. AB#913: "Clean up code"
    // (Refactor) is a kind of its own with the flag on, as AddFeature is.
    private TaskKind CompileTaskKind(Ulid runId)
    {
        if (!featureTasks.Value.Enabled)
        {
            return TaskKind.FixBug;
        }
        var kind = taskKinds().KindFor(runId);
        return kind is TaskKind.AddFeature or TaskKind.Refactor ? kind : TaskKind.FixBug;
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

    // A fault is not the intent's doing: refused draft_invalid now (fail closed), never journaled,
    // and marked compile_fault:<type> so the bench can tell it from a real refusal.
    private static CompileRound Fault(Exception ex, string detail, int drafts, string intentHash)
        => Refused(CompileRefusalCode.DraftInvalid, $"compile_fault:{ex.GetType().Name}: {detail}", drafts, intentHash) with { Fault = true };

    private static CompileRound Refused(CompileRefusalCode code, string detail, int drafts, string intentHash) => new()
    {
        Status = StatusRefused,
        RefusalCode = code,
        RefusalDetail = detail,
        Drafts = drafts,
        IntentHash = intentHash,
    };

    private async Task<OwnerAnswer> AwaitAnswerAsync(Ulid runId, string message, int round, TimeSpan timeout, CancellationToken ct)
    {
        var since = DateTimeOffset.UtcNow;
        var waited = Stopwatch.StartNew();
        phaseRecorder.BeginOwnerWait(runId, since, since + timeout);
        try
        {
            return await inputAwaiter.AwaitOwnerAnswerAsync(runId.ToString(), message, timeout, ct).ConfigureAwait(false);
        }
        catch (QuestionUndeliveredException ex)
        {
            logger.LogWarning("Run {RunId} could not deliver clarify round {Round} to the owner; it stops without a guessed answer.", runId, round);
            throw new ClarifyTimedOutException(round, ex, undelivered: true);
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

        public bool Fault { get; init; }

        public IReadOnlyList<RefusedDraftCriterion> DraftCriteria { get; init; }
    }

    private sealed class DraftCountingGateway(IModelGateway inner) : IModelGateway
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public ModelResponse LastResponse { get; private set; }

        public async Task<ModelResponse> CallAsync(ModelRequest request, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            return LastResponse = await inner.CallAsync(request, ct).ConfigureAwait(false);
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

        public bool Contains(string kind) => _replay.ContainsKey(kind);

        public async Task<(T Value, bool Replayed)> RunAsync<T>(string kind, Func<CancellationToken, Task<T>> activity, CancellationToken ct, Func<T, bool> journalIf = null)
        {
            if (_replay.TryGetValue(kind, out var json))
            {
                var replayed = JsonSerializer.Deserialize<T>(json, AQueenJson.Options)
                    ?? throw new InvalidOperationException($"journal entry '{kind}' of run {_runId} deserialized to null.");
                return (replayed, true);
            }

            var value = await activity(ct).ConfigureAwait(false);
            if (journalIf is not null && !journalIf(value))
            {
                return (value, false);
            }

            var result = JsonSerializer.Serialize(value, AQueenJson.Options);
            await _runStore
                .AppendActivityAsync(new ActivityJournalEntry(_runId, ControlPlaneLedger.StepNumber, kind, result, DateTimeOffset.UtcNow), ct)
                .ConfigureAwait(false);
            _replay[kind] = result;
            return (value, false);
        }
    }
}

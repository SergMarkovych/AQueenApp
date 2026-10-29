using System.Text;
using System.Text.Json;
using AQueen.App.Engine.Ants;
using AQueen.App.Engine.Exceptions;
using AQueen.App.Engine.Persistence;
using AQueen.App.Engine.Repair;
using AQueen.App.Engine.Runtime;
using AQueen.Types;
using AQueen.Types.Acceptance;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Configurations;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using AQueen.Types.Serialization;
using AQueen.Types.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AQueen.App.Engine.Deliberation;

// Top-level orchestrator. Authorises a run, drives Planner -> Ant -> Critic,
// writes contract.json + outcome.json/outcome.md, runs the Healer on failure,
// and surfaces the final Outcome to the caller (the HTTP RunFacade in Phase D).
public sealed class Queen
{
    // v1 single-pass acceptance: there is no multi-attempt acceptance loop yet, so
    // every review is attempt 1 of a ceiling that leaves 'rejected' as 'rejected'
    // (not review_queue). The retry loop that makes these load-bearing is AB#749/750.
    private const int AcceptanceAttempt = 1;
    private const int AcceptanceMaxAttempts = 4;

    private readonly Planner _planner;
    private readonly Critic _critic;
    private readonly Healer _healer;
    private readonly IExecutionAnt _ant;
    private readonly RunStore _runStore;
    private readonly IContentStore _contentStore;
    private readonly IDiffSnapshotter _diffSnapshotter;
    private readonly SemanticGrader _semanticGrader;
    private readonly IReferenceTestsRunner _referenceTestsRunner;
    private readonly IDomainVerificationRunner _domainVerificationRunner;
    private readonly IMemoryRecall _recall;
    private readonly IMemoryProvenanceResolver _provenanceResolver;
    private readonly IRunPhaseRecorder _phaseRecorder;
    private readonly IRunRiskHintSource _riskHints;
    private readonly bool _lightLaneEnabled;
    private readonly RunIsolation _isolation;
    private readonly ILightLaneAuditQueue _audits;
    private readonly IReadOnlyDictionary<ActionKind, ActionCapability> _capabilities;
    private readonly ContractCompilerMode _compilerMode;
    private readonly IContractCompilerShadow _compilerShadow;
    private readonly IContractCompilerLive _compilerLive;
    private readonly IRunAcceptanceRecorder _acceptance;
    private readonly ILogger<Queen> _logger;

    // v1 has one Ant type; IdeAnt is injected directly. Routing logic (the King
    // role per ADR-0004) becomes a separate component when a second Ant ships.
    public Queen(Planner planner, Critic critic, Healer healer, IExecutionAnt ant, RunStore runStore, IContentStore contentStore, IDiffSnapshotter diffSnapshotter, SemanticGrader semanticGrader, IReferenceTestsRunner referenceTestsRunner, IDomainVerificationRunner domainVerificationRunner, IMemoryRecall recall, IMemoryProvenanceResolver provenanceResolver, IRunPhaseRecorder phaseRecorder, IRunRiskHintSource riskHints, IOptions<GovernanceLaneOptions> laneOptions, ILightLaneAuditQueue audits, IOptions<ContractCompilerOptions> compilerOptions, IContractCompilerShadow compilerShadow, IContractCompilerLive compilerLive, IRunAcceptanceRecorder acceptance, ILogger<Queen> logger, BenchNonIsolatedSwitch benchSwitch = null)
    {
        ArgumentNullException.ThrowIfNull(planner);
        ArgumentNullException.ThrowIfNull(critic);
        ArgumentNullException.ThrowIfNull(healer);
        ArgumentNullException.ThrowIfNull(ant);
        ArgumentNullException.ThrowIfNull(runStore);
        ArgumentNullException.ThrowIfNull(contentStore);
        ArgumentNullException.ThrowIfNull(diffSnapshotter);
        ArgumentNullException.ThrowIfNull(semanticGrader);
        ArgumentNullException.ThrowIfNull(referenceTestsRunner);
        ArgumentNullException.ThrowIfNull(domainVerificationRunner);
        ArgumentNullException.ThrowIfNull(recall);
        ArgumentNullException.ThrowIfNull(provenanceResolver);
        ArgumentNullException.ThrowIfNull(phaseRecorder);
        ArgumentNullException.ThrowIfNull(riskHints);
        ArgumentNullException.ThrowIfNull(laneOptions);
        ArgumentNullException.ThrowIfNull(audits);
        ArgumentNullException.ThrowIfNull(compilerOptions);
        ArgumentNullException.ThrowIfNull(compilerShadow);
        ArgumentNullException.ThrowIfNull(compilerLive);
        ArgumentNullException.ThrowIfNull(acceptance);
        ArgumentNullException.ThrowIfNull(logger);
        _planner = planner;
        _critic = critic;
        _healer = healer;
        _ant = ant;
        _runStore = runStore;
        _contentStore = contentStore;
        _diffSnapshotter = diffSnapshotter;
        _semanticGrader = semanticGrader;
        _referenceTestsRunner = referenceTestsRunner;
        _domainVerificationRunner = domainVerificationRunner;
        _recall = recall;
        _provenanceResolver = provenanceResolver;
        _phaseRecorder = phaseRecorder;
        _riskHints = riskHints;
        _lightLaneEnabled = laneOptions.Value.LightLaneEnabled;
        _isolation = GovernanceLaneOptions.IsolationStamp(laneOptions.Value, benchSwitch?.Present == true);
        _audits = audits;
        _capabilities = compilerOptions.Value.RequireActionCapabilities();
        _compilerMode = compilerOptions.Value.Mode;
        _compilerShadow = compilerShadow;
        _compilerLive = compilerLive;
        _acceptance = acceptance;
        _logger = logger;
    }

    // The runId is supplied by the caller (the HTTP layer registers a run and
    // returns its id before execution begins, so 202 responses carry the id).
    public async Task<Outcome> RunAsync(Ulid runId, string goal, string workingDir, DomainContext domain, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(goal);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDir);

        // Deliberation: produce and seal the contract. ADR-0022 Phase 4: under Live the compiled
        // contract replaces Plan's; a refusal or an unanswered clarify ends the run from inside
        // CompileAsync, so nothing below runs for it. Off and Shadow keep Plan. The mode is pinned
        // per run: a resumed run keeps the path it first deliberated on, whatever the setting now.
        var pin = await DeliberationPinAsync(runId, ct).ConfigureAwait(false);
        var live = pin is DeliberationPin.Compiled or DeliberationPin.CompiledReplayOnly
            || (pin == DeliberationPin.Fresh && _compilerMode == ContractCompilerMode.Live);
        ExecutionContract contract;
        if (live)
        {
            _phaseRecorder.Enter(runId, RunPhase.Planning);
            contract = await _compilerLive
                .CompileAsync(runId, goal, workingDir, domain, replayOnly: pin == DeliberationPin.CompiledReplayOnly, ct)
                .ConfigureAwait(false);
        }
        else
        {
            contract = pin == DeliberationPin.Planned
                ? await PlannedContractOnResumeAsync(runId, goal, workingDir, domain, ct).ConfigureAwait(false)
                : _planner.Plan(goal, workingDir, runId, domain);
        }

        // validate_before_execute gate (AB#530): a sealed-but-invalid contract
        // must never run. Fires BEFORE the contract is persisted and BEFORE the
        // Ant, so an unverifiable contract leaves no run tree and does no work.
        // The throw propagates to RunExecutionService's catch -> runIndex.Fail,
        // which records the run Failed with the concrete violations. No local
        // try/catch here by design — the propagation IS the failure path.
        var violations = ContractValidator.Validate(contract, _capabilities);
        if (violations.Count > 0)
        {
            throw new ContractValidationException(violations);
        }

        // ADR-0023: the lane is resolved once, here. Phase 2: the run executes Light only when
        // the Light-lane switch is on and the resolved lane is Light at effective Low; with
        // the switch off (the default) every run executes Full, exactly as in Phase 1.
        // Under Live the lane reads the compiled contract, and a class the compiler raised above
        // the Planner default also fills the resolver's compiler_raise slot.
        var lane = GovernanceLaneResolver.Resolve(contract, new LaneInputs(OwnerHint: OwnerHintFor(runId), CompilerRaise: live ? CompilerRaise(contract) : null));
        var executedLane = GovernanceLaneResolver.Executed(lane, _lightLaneEnabled);
        _logger.LogInformation(
            "Run {RunId} resolves to the {ResolvedLane} lane (effective risk {EffectiveRiskClass}); executing {ExecutedLane}.",
            runId, lane.Lane, lane.EffectiveRiskClass, executedLane);

        // AB#812: each stage records itself as it starts (best-effort, never fails the
        // run); only stages that actually run are entered. Planning is entered AFTER the
        // gate above (Plan + Validate are synchronous) so a rejected contract still
        // leaves no run tree.
        if (!live)
        {
            _phaseRecorder.Enter(runId, RunPhase.Planning);
        }
        await _runStore.WriteContractAsync(contract, ct).ConfigureAwait(false);

        // ADR-0022 Phase 3: Plan stays authoritative. The shadow only records what the
        // compiler would have done; it returns nothing, and a fault in it never reaches the run.
        if (!live && _compilerMode == ContractCompilerMode.Shadow)
        {
            await ObserveCompilerShadowAsync(runId, goal, workingDir, domain, contract, ct).ConfigureAwait(false);
        }

        // AB#746: governed cross-run recall. Null when disarmed (default-OFF) — the
        // ant then behaves exactly as before. Best-effort: recall is illumination, not
        // load-bearing, so a read/persist failure must NOT fail an otherwise-valid run
        // (same stance as RunModeDispatcher.RecordMemoryAsync). recall.json is the
        // join point for the AB#745 memory-FC attribution instrument.
        // AB#771: best-effort must not mean silent. When recall is ARMED and the read
        // fails, the operator asked for memory governance and did not get it — so the
        // failure is carried to the Critic as a floor-raising signal instead of being
        // laundered into "recall disarmed". Only the exception TYPE is carried: the
        // reason reaches the Critic's model prompt, and ex.Message can quote store
        // content an attacker influenced. A DISARMED failure stays silent so the
        // disarmed path remains byte-identical.
        //
        // The catch deliberately spans BOTH legs: a successful read whose PERSIST fails
        // discards the claims too, preserving the invariant "the ant used memory =>
        // recall.json exists". Keeping the claims after a failed write would trade a
        // fail-closed illumination loss for a fail-open ATTRIBUTION loss and silently
        // corrupt the AB#745 memory-FC join. Do not "recover" the claims here.
        //
        // IsArmed is read BEFORE the try: IMemoryRecall is public, and an implementation
        // whose IsArmed throws must not turn a best-effort memory failure into a
        // run-killing exception that also destroys the original diagnostic.
        var recallArmed = _recall.IsArmed;
        RecallContext? recall = null;
        string? memoryUnavailableReason = null;
        if (recallArmed)
        {
            _phaseRecorder.Enter(runId, RunPhase.Recall);
        }
        try
        {
            recall = await _recall.RecallAsync(goal, ct).ConfigureAwait(false);
            if (recall is not null)
            {
                await _runStore.WriteRecallAsync(runId, recall, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex,
                "Governed recall failed for run {RunId}; continuing without recall.", runId);
            recall = null;
            if (recallArmed)
            {
                memoryUnavailableReason = ex.GetType().Name;
            }
        }

        // Runtime adaptive execution: the Ant runs the loop and writes the ledger.
        _phaseRecorder.Enter(runId, RunPhase.Acting);
        var antResult = await _ant.RunAsync(contract, recall, executedLane, ct).ConfigureAwait(false);

        // ADR-0021 D3: a pause is not an end. Nothing below may run for it — no review,
        // grade, outcome.json or acceptance record — so a resume can still finish the run.
        if (antResult.Pause is { } pause)
        {
            _logger.LogInformation("Run {RunId} paused at step {Step} waiting for the owner's answer.", runId, pause.Step);
            throw new RunPausedException(pause.Step, pause.Question);
        }

        // AB#800: snapshot the visible tests and changed files for the Critic NOW — the
        // reference runner below mirrors holdout tests into the same tests/ dir.
        var rubricEvidence = RubricEvidence.Capture(contract, antResult.Ledger);

        // Phase 2 of ADR-0010: for contracts with ReferenceTestsCheck
        // criteria, materialize the hidden test set into workingDir/tests/
        // and run them. No-op for contracts without reference tests.
        // Runs BEFORE the Critic so the Critic sees the truth-grade results.
        _phaseRecorder.Enter(runId, RunPhase.ReferenceTests);
        var augmentedCriteria = await _referenceTestsRunner
            .RunAsync(contract, antResult.SuccessCriteria, ct)
            .ConfigureAwait(false);

        // Phase 2 of ADR-0011: route DomainCheck criteria to their domain-pack
        // evaluators (by DomainId) so domain verdicts flow into the same
        // patching + Critic + Outcome path. No-op for contracts without
        // DomainChecks.
        _phaseRecorder.Enter(runId, RunPhase.DomainChecks);
        augmentedCriteria = await _domainVerificationRunner
            .RunAsync(contract, augmentedCriteria, antResult.Ledger, ct)
            .ConfigureAwait(false);

        // The reference-tests outcome flips the mechanical result in both
        // directions. Extracted as ApplyReferenceTestPatching for direct
        // test access — see QueenSynthesizeFailureTests.cs.
        var (finalResult, finalFailureHandling) = ApplyReferenceTestPatching(
            antResult.Result, antResult.FailureHandling, augmentedCriteria, antResult.Ledger);

        // Phase 1 of ADR-0009: snapshot the working-dir diff. Computed from
        // the ledger's edit_file / replace_in_file / create_file actions; last-write-wins per path. Written
        // even when the run failed. Computed ONCE here, BEFORE the Critic so
        // the Critic can see the actual file changes (AB#315) and so the
        // semantic grader below reuses the same snapshot.
        _phaseRecorder.Enter(runId, RunPhase.Diff);
        var diffSnapshot = _diffSnapshotter.Compute(runId, antResult.Ledger);
        await _runStore.WriteDiffSnapshotAsync(diffSnapshot, ct).ConfigureAwait(false);

        // AB#747: re-resolve recalled provenance against the run store before the
        // Critic sees it — a claim's SourceRunId label could be forged/poisoned, so we
        // verify it chains to a real completed run rather than trusting it. Null when
        // recall is disarmed or empty (absence over fallback — the disarmed path stays
        // byte-identical). Fail-CLOSED, not fail-open: the resolver never throws except
        // OperationCanceledException, but if it somehow does, a total failure must raise
        // the floor exactly like any unresolved claim — so we synthesize an all-unresolved
        // result rather than null, otherwise a poisoned read that crashes the resolver
        // would silently skip the check and let the forged provenance through.
        IReadOnlyList<ProvenanceCheckResult>? provenance = null;
        if (recall is { Claims.Count: > 0 })
        {
            try
            {
                provenance = await _provenanceResolver.ResolveAsync(recall, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex,
                    "Provenance resolution failed for run {RunId}; treating all recalled claims as unresolved.", runId);
                provenance = AllUnresolved(recall, "provenance resolution failed: " + ex.GetType().Name);
            }
        }

        // AB#751: assemble the Evidence Bundle from the run's real artifacts (the
        // diff the run produced) BEFORE the Critic, so the born-verified
        // AcceptanceDecision references it by content-hash. evidencePresent tracks
        // whether MATERIAL work (a diff) exists — a report-only bundle is not
        // evidence and cannot reach 'accepted'.
        var acceptanceCreatedAt = DateTimeOffset.UtcNow;
        var (evidence, evidencePresent) = BuildEvidenceBundle(
            runId, contract, diffSnapshot, antResult.Ledger, acceptanceCreatedAt);

        // AB#753: persist every artifact/log payload the bundle references by
        // content-hash into the content store, so each content_ref resolves to its
        // exact bytes. Derived from the same byte sources BuildEvidenceBundle hashes.
        await PersistEvidencePayloadsAsync(
            _contentStore, runId, diffSnapshot, antResult.Ledger, ct).ConfigureAwait(false);

        // AB#753: contract freeze — verify the persisted contract.json still hashes to
        // the contract_ref the decision will carry, BEFORE the Critic judges. A tampered
        // frozen contract throws (fail-closed) rather than being judged as the sealed one.
        await _runStore.VerifyContractFreezeAsync(runId, evidence.ContractRef, ct).ConfigureAwait(false);

        // Repair & learning: the Critic reviews the ledger AND the diff. Layer 1 is the
        // mechanical floor derived from the (augmented) result + success criteria, LIFTED
        // by memory governance — unresolved provenance (AB#747) or an armed-but-unavailable
        // memory layer (AB#771) each raise it to Concerns. Layer 2 is an LLM score combined
        // deterministically against the governance threshold (ADR-0015) on top of that
        // lifted floor (AB#780). The diff lets it flag collateral edits unrelated to the
        // failing test (AB#315). The review also yields the born-verified AcceptanceDecision.
        _phaseRecorder.Enter(runId, RunPhase.Critic);
        var review = await _critic
            .ReviewAsync(
                contract, antResult.Ledger, finalResult, augmentedCriteria, diffSnapshot,
                new AcceptanceInputs(evidence, evidencePresent, AcceptanceAttempt, AcceptanceMaxAttempts),
                provenance, memoryUnavailableReason, rubricEvidence, executedLane, antResult.Escalated, ct)
            .ConfigureAwait(false);
        var verdict = review.Verdict;

        // ADR-0023 D4: whether this review actually skipped the judge. A Light run whose floor
        // was lifted, or that escalated, was reviewed on Full and is treated as Full below.
        var reviewedLight = AcceptanceDecisionFactory.IsSkippedByLane(review.Decision.GateL2);
        var notes = review.Notes;

        // Phase 2 of ADR-0009: observational semantic grade. Runs only when
        // there's a diff to grade and the mechanical floor is Success — we
        // don't burn an LLM call grading a no-op or a confirmed-failed run.
        // Returns null when skipped; Outcome.SemanticGrade stays null in JSON.
        // ADR-0023 D4: a Light review that skipped the judge skips this LLM layer too.
        SemanticGrade? semanticGrade = null;
        string? semanticGradeNotes = null;
        if (!reviewedLight && diffSnapshot.Entries.Count > 0 && finalResult == OutcomeResult.Success)
        {
            _phaseRecorder.Enter(runId, RunPhase.Grading);
            var graded = await _semanticGrader.GradeAsync(contract, diffSnapshot, ct).ConfigureAwait(false);
            if (graded is { } g)
            {
                semanticGrade = g.Grade;
                semanticGradeNotes = g.Notes;
            }
        }

        var outcome = new Outcome(
            RunId: runId,
            ContractId: contract.ContractId,
            TaskId: contract.TaskId,
            Result: finalResult,
            TotalSteps: antResult.TotalSteps,
            TotalDurationMs: antResult.TotalDurationMs,
            TotalUsage: antResult.TotalUsage,
            SuccessCriteria: augmentedCriteria,
            CriticVerdict: verdict,
            CriticNotes: notes,
            FailureHandling: finalFailureHandling,
            SemanticGrade: semanticGrade,
            SemanticGradeNotes: semanticGradeNotes,
            Escalated: antResult.Escalated,
            Escalation: antResult.Escalation,
            MaxNonAdvancingStreak: antResult.MaxNonAdvancingStreak,
            PromotedFrom: ResolvePromotedFrom(antResult, finalResult),
            ClaimedDoneBeforeStop: ResolveClaimedDoneBeforeStop(antResult, finalResult),
            MemoryUnavailableReason: memoryUnavailableReason,
            Lane: executedLane,
            ResolvedLane: lane.Lane,
            EffectiveRiskClass: lane.EffectiveRiskClass,
            RiskFloorRules: lane.FloorRules,
            FloorCauseClasses: review.FloorCauseClasses,
            Isolation: _isolation);

        await _runStore.WriteOutcomeAsync(outcome, ct).ConfigureAwait(false);

        // AB#751: persist the acceptance verification record. AB#754 seals it into the
        // hash chain on write - RunStore signs it over the current ledger head and
        // populates LedgerEventRef, so the decision is tamper-evident alongside the
        // entries it judged (RunStore.cs SignAsync; covered by
        // LedgerChainTests.AcceptanceDecision_LedgerEventRef_IsPopulated_AndChainsToLedgerHead).
        var sealedDecision = await _runStore.WriteAcceptanceAsync(review.Decision, runId, ct).ConfigureAwait(false);
        RecordAcceptance(runId, sealedDecision);

        if (finalFailureHandling is { } failure)
        {
            _phaseRecorder.Enter(runId, RunPhase.Healing);
            await _healer.HandleAsync(failure, contract, ct).ConfigureAwait(false);
        }

        // ADR-0023 D5: an accepted Light review that skipped the judge is due for the post-hoc
        // L2 audit: every time while only the owner hint supports its Low (owner decision
        // 2026-10-27), else by the keyed sample. An acceptance-audit.json already in place was written by run code
        // (the audit has not run yet): that is tampering, so the audit is forced. Submitting
        // only samples and enqueues; the judge runs after the run, off this path.
        if (executedLane == GovernanceLane.Light)
        {
            var planted = _runStore.HasAcceptanceAudit(runId);
            if (reviewedLight || planted)
            {
                await SubmitAuditAsync(new LightLaneAuditRequest(
                    runId, contract, antResult.Ledger, finalResult, augmentedCriteria, diffSnapshot,
                    new AcceptanceInputs(evidence, evidencePresent, AcceptanceAttempt, AcceptanceMaxAttempts),
                    provenance, memoryUnavailableReason, rubricEvidence, sealedDecision), planted, ct).ConfigureAwait(false);
            }
        }

        return outcome;
    }

    private async Task ObserveCompilerShadowAsync(Ulid runId, string goal, string workingDir, DomainContext domain, ExecutionContract contract, CancellationToken ct)
    {
        try
        {
            await _compilerShadow.ObserveAsync(runId, goal, workingDir, domain, contract, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The compiler shadow failed for run {RunId}; the run continues on the Plan contract.", runId);
        }
    }

    // AB#839: the run list's copy of the sealed verdict. The decision is already sealed, so a
    // failed write is logged rather than failing the run; the list then reads the decision.
    private void RecordAcceptance(Ulid runId, AcceptanceDecision decision)
    {
        try
        {
            _acceptance.Record(runId, RunAcceptanceSummary.From(decision));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Recording the acceptance summary of run {RunId} failed; the run list reads its decision instead.", runId);
        }
    }

    // The run's outcome and decision are already sealed, so a failure to queue its audit is
    // logged loudly rather than failing a completed run.
    private async Task SubmitAuditAsync(LightLaneAuditRequest request, bool force, CancellationToken ct)
    {
        try
        {
            await _audits.TrySubmitAsync(request, force, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Queuing the Light-lane audit for run {RunId} failed (forced: {Forced}).", request.RunId, force);
        }
    }

    internal enum DeliberationPin
    {
        Fresh,
        Planned,
        Compiled,
        CompiledReplayOnly,
    }

    // The pin is read only from the chain-verified ledger: the journal and contract.json are
    // unsigned, so a planted journal key can never route a run into the compiler. Under Live, any
    // signed compiler event pins the run Compiled (AB#849's run.started is not one). Under Off or Shadow (the kill switch) only
    // a signed contract.compiled does, and then as a replay of that verified contract; nothing is
    // compiled or asked afresh. A run with a contract.json or Ant journal entries and no such
    // event is Planned; anything else has not deliberated yet. The run-start test baseline is not
    // an Ant entry: a Live compile captures it before any ledger event (AB#766), and every path
    // writes contract.json before the Ant starts.
    private async Task<DeliberationPin> DeliberationPinAsync(Ulid runId, CancellationToken ct)
    {
        var ledger = await _runStore.ReadLedgerAsync(runId, ct).ConfigureAwait(false);
        var signed = _runStore.HasLedgerSigner && ledger.All(e => e.EntryHmac is not null);
        var events = signed
            ? ledger.Where(e => ControlPlaneLedger.IsControlPlane(e)
                && string.Equals(e.ActorId, ControlPlaneLedger.CompilerActorId, StringComparison.Ordinal)
                && e.RunId.Equals(runId)).ToList()
            : [];

        if (_compilerMode == ContractCompilerMode.Live && events.Count > 0)
        {
            return DeliberationPin.Compiled;
        }
        if (_compilerMode != ContractCompilerMode.Live
            && events.Exists(e => string.Equals(e.ObservedState?.SchemaRef, ControlPlaneLedger.ContractCompiled, StringComparison.Ordinal)))
        {
            return DeliberationPin.CompiledReplayOnly;
        }

        var journal = await _runStore.ReadJournalAsync(runId, ct).ConfigureAwait(false);
        var antStarted = journal.Any(e => !(e.StepNumber == ControlPlaneLedger.StepNumber && e.Kind.StartsWith("compile_", StringComparison.Ordinal))
            && !JournaledRunStartBaseline.IsBaselineEntry(e));
        return antStarted || File.Exists(Path.Combine(_runStore.RunDirectory(runId), "contract.json"))
            ? DeliberationPin.Planned
            : DeliberationPin.Fresh;
    }

    // A resumed planned run keeps its sealed contract.json, but only after checking it is what the
    // Planner produces for this run (ids and seal timestamps aside): contract.json is unsigned and run
    // code can rewrite it, so one that differs is dropped for a fresh Planner contract.
    private async Task<ExecutionContract> PlannedContractOnResumeAsync(Ulid runId, string goal, string workingDir, DomainContext domain, CancellationToken ct)
    {
        var fresh = _planner.Plan(goal, workingDir, runId, domain);
        ExecutionContract persisted;
        try
        {
            persisted = await _runStore.ReadContractAsync(runId, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "The sealed contract of resumed run {RunId} could not be read; it continues on a fresh Planner contract.", runId);
            return fresh;
        }

        if (persisted is not null)
        {
            var aligned = fresh with { ContractId = persisted.ContractId, TaskId = persisted.TaskId, CreatedAt = persisted.CreatedAt, SealedAt = persisted.SealedAt, ExpiresAt = persisted.ExpiresAt };
            if (string.Equals(AcceptanceRefs.ContractRef(aligned), AcceptanceRefs.ContractRef(persisted), StringComparison.Ordinal))
            {
                return persisted;
            }
        }

        _logger.LogWarning("The sealed contract of resumed run {RunId} is not the Planner's; it continues on a fresh Planner contract.", runId);
        return fresh;
    }

    // ADR-0023 D2: only a class above the Planner default is a raise; Medium is the default.
    internal static RiskClass? CompilerRaise(ExecutionContract contract)
        => RiskFloor.Rank(contract.RiskClass) > RiskFloor.Rank(RiskClass.Medium) ? contract.RiskClass : null;

    // A failed lookup is recorded as no hint, which can only keep the run on Full.
    private RiskClass? OwnerHintFor(Ulid runId)
    {
        try
        {
            return _riskHints.OwnerHintFor(runId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Reading the risk hint for run {RunId} failed; resolving the lane with no hint.", runId);
            return null;
        }
    }

    // AB#747: the fail-closed total-failure result. When ResolveAsync itself throws
    // (not just a per-claim probe error), every recalled claim is treated as unresolved
    // so the total failure raises the Critic floor to Concerns exactly like a single
    // unresolved claim would — never fail-open to null. Extracted for direct unit test.
    internal static IReadOnlyList<ProvenanceCheckResult> AllUnresolved(RecallContext recall, string reason)
    {
        var results = new List<ProvenanceCheckResult>(recall.Claims.Count);
        foreach (var claim in recall.Claims)
        {
            results.Add(new ProvenanceCheckResult(claim.EventId, claim.SourceRunId, ProvenanceStatus.SourceUnreadable, reason));
        }
        return results;
    }

    // AB#46 (extracted from Queen.RunAsync body for direct unit testing):
    // Two-direction reconciliation between the Ant's in-loop result and
    // the ReferenceTestsRunner's augmented criteria. Pure function; no
    // side effects, no dependencies.
    internal static (EvidenceBundle Bundle, bool EvidencePresent) BuildEvidenceBundle(
        Ulid runId,
        ExecutionContract contract,
        DiffSnapshot diff,
        IReadOnlyList<ExecutionLedgerEntry> ledger,
        DateTimeOffset createdAt)
    {
        var (artifacts, evidencePresent, _, logsRef) = AssembleEvidencePayloads(runId, diff, ledger);

        var bundle = new EvidenceBundle(
            TaskId: contract.TaskId.Value,
            ContractRef: AcceptanceRefs.ContractRef(contract),
            ProducedBy: new Producer(AgentId: "ide-ant", RunId: runId.Value, Model: contract.ModelProfileRef),
            CreatedAt: createdAt,
            Artifacts: artifacts.Select(a => a.Item).ToList(),
            LogsRef: logsRef);

        return (bundle, evidencePresent);
    }

    // AB#753: PUT every payload the Evidence Bundle references by content-hash into the
    // content store. Derived from the SAME byte sources AssembleEvidencePayloads hashes,
    // so the stored blobs' addresses match the bundle's content_refs exactly and every
    // ref resolves. Called AFTER BuildEvidenceBundle so the two agree by construction.
    internal static async Task PersistEvidencePayloadsAsync(
        IContentStore store,
        Ulid runId,
        DiffSnapshot diff,
        IReadOnlyList<ExecutionLedgerEntry> ledger,
        CancellationToken ct)
    {
        var (artifacts, _, logsPayload, _) = AssembleEvidencePayloads(runId, diff, ledger);
        foreach (var (_, payload) in artifacts)
        {
            await store.PutAsync(runId, payload, ct).ConfigureAwait(false);
        }
        await store.PutAsync(runId, logsPayload, ct).ConfigureAwait(false);
    }

    // Single source of truth for the bundle's artifacts + logs and their raw payload
    // bytes: a Diff artifact per changed path (after-content), or a single Report
    // artifact (the runId) when there is no material change, plus the serialized ledger
    // as the logs payload. The content_ref of each item equals AcceptanceRefs.ContentRef
    // over its payload, so building the bundle and persisting the payloads never diverge.
    private static (List<(ArtifactItem Item, byte[] Payload)> Artifacts, bool EvidencePresent, byte[] LogsPayload, string LogsRef)
        AssembleEvidencePayloads(Ulid runId, DiffSnapshot diff, IReadOnlyList<ExecutionLedgerEntry> ledger)
    {
        var artifacts = new List<(ArtifactItem Item, byte[] Payload)>();
        foreach (var e in diff.Entries)
        {
            var payload = Encoding.UTF8.GetBytes(e.AfterContent);
            artifacts.Add((
                new ArtifactItem(
                    Name: e.Path,
                    Kind: ArtifactKind.Diff,
                    ContentRef: AcceptanceRefs.ContentRef(payload),
                    MediaType: "text/x-diff"),
                payload));
        }

        var evidencePresent = artifacts.Count > 0;
        if (!evidencePresent)
        {
            var payload = Encoding.UTF8.GetBytes(runId.Value);
            artifacts.Add((
                new ArtifactItem(
                    Name: "no-file-changes",
                    Kind: ArtifactKind.Report,
                    ContentRef: AcceptanceRefs.ContentRef(payload),
                    MediaType: "text/plain"),
                payload));
        }

        var logsPayload = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(ledger, AQueenJson.Options));
        var logsRef = AcceptanceRefs.ContentRef(logsPayload);

        return (artifacts, evidencePresent, logsPayload, logsRef);
    }

    // AB#46 (extracted from Queen.RunAsync body for direct unit testing):
    // Two-direction reconciliation between the Ant's in-loop result and
    // the ReferenceTestsRunner's augmented criteria. Pure function; no
    // side effects, no dependencies.
    internal static (OutcomeResult Result, FailureHandling? FailureHandling) ApplyReferenceTestPatching(
        OutcomeResult antResult,
        FailureHandling? antFailureHandling,
        IReadOnlyList<CriterionResult> augmentedCriteria,
        IReadOnlyList<ExecutionLedgerEntry> ledger)
    {
        if (antResult == OutcomeResult.Success
            && augmentedCriteria.Any(c => c.Status == CriterionStatus.Fail))
        {
            // Direction 1 (AB#35): Ant said Success but ref-tests failed.
            // Demote. ADR-0010 mechanical-truth-end-to-end: the Healer
            // must respond to reference-test failures the same way it
            // responds to Ant-detected failures. The Ant returned no
            // FailureHandling because its own loop succeeded — synthesize
            // one here so the bottom-of-function Healer dispatch fires.
            return (OutcomeResult.Failure,
                antFailureHandling ?? SynthesizeReferenceTestFailure(ledger, augmentedCriteria));
        }
        // Gate ordering matters: the All(Pass) conjunction is the
        // load-bearing safety here; IsPromotableStopCondition is a
        // secondary narrowing. A reviewer who wonders whether the
        // StopCondition gate is too narrow (e.g. excluding a future
        // promotable case) should reason about All(Pass) — if every
        // augmented criterion passed against the real working state,
        // the run succeeded by definition, regardless of how the
        // in-loop Ant terminated. The StopCondition narrowing exists
        // only to exclude failure modes that terminated WITHOUT ever
        // reaching the criteria-evaluation gate.
        if (antResult == OutcomeResult.Failure
            && augmentedCriteria.Count > 0
            && augmentedCriteria.All(c => c.Status == CriterionStatus.Pass)
            && IsPromotableStopCondition(antFailureHandling))
        {
            // Direction 2 (AB#45): Ant returned Failure but the post-Ant
            // augmented criteria all pass. The load-bearing safety check
            // is the All(Pass) conjunction; the StopCondition gate is a
            // secondary narrowing to exclude failures that terminated
            // without ever evaluating criteria (contract violation,
            // timeout, budget exhaustion, max-steps, model error).
            //
            // Why the Ant returns Failure when criteria DO pass: its
            // in-loop CriteriaEvaluator (CriteriaEvaluator.cs:78) returns
            // false for any CheckSpec that isn't ExitCodeCheck or
            // FileUnchangedCheck — so a ReferenceTestsCheck criterion
            // always evaluates false in-loop because the reference suite
            // is materialized only by ReferenceTestsRunner, AFTER the
            // Ant returns. When the agent text-stops with one of those
            // in the success set, AllPass(criteria) is always false →
            // Stop(VerificationFailed). The post-Ant Runner then runs
            // the real suite and confirms pass; this branch reconciles.
            return (OutcomeResult.Success, null);
        }
        return (antResult, antFailureHandling);
    }

    // AB#46 (renamed from IsCriteriaDrivenFailure): which StopConditions
    // are eligible for Failure→Success promotion when the post-Ant
    // augmented criteria all pass. The promotion's real safety comes
    // from the All(Pass) co-gate at the call site — this method is a
    // secondary narrowing that excludes failures which terminated
    // without ever reaching the in-loop criteria-evaluation gate
    // (contract violation, timeouts, budget exhaustion, max-steps,
    // model errors). For those failure modes the agent didn't get to
    // the AllPass branch in IdeAnt.cs:160-166 at all; their failure is
    // structural, not "in-loop criteria couldn't evaluate ReferenceTestsCheck".
    //
    // Treat absent FailureHandling as "Ant returned Failure with no
    // diagnostic context" → conservatively NOT promotable; we only
    // promote when we can positively identify the StopCondition that
    // corresponds to the criteria-evaluation path.
    internal static bool IsPromotableStopCondition(FailureHandling? failureHandling)
        => failureHandling is { StopCondition: StopCondition.VerificationFailed };

    // Which StopCondition a Success outcome was promoted from, or null when it was not
    // promoted. A non-success Ant result that ends Success here was promoted by
    // ApplyReferenceTestPatching, so its own FailureHandling names the original stop;
    // an Ant Success carries the Ant's own terminal re-verify marker. A final non-success
    // (including a Direction-1 demotion of a promoted Ant Success) is never "promoted".
    internal static StopCondition? ResolvePromotedFrom(AntRunResult antResult, OutcomeResult finalResult)
    {
        ArgumentNullException.ThrowIfNull(antResult);
        if (finalResult != OutcomeResult.Success)
        {
            return null;
        }
        if (antResult.Result == OutcomeResult.Success)
        {
            return antResult.PromotedFrom;
        }
        return antResult.FailureHandling?.StopCondition;
    }

    // The claim-then-stall signal belongs to non-success outcomes only: a run the Queen
    // promoted to Success drops it. A demoted Ant Success stays null — that run did not
    // stop, it was graded down, and the Ant recorded no claim for it.
    internal static bool? ResolveClaimedDoneBeforeStop(AntRunResult antResult, OutcomeResult finalResult)
    {
        ArgumentNullException.ThrowIfNull(antResult);
        return finalResult == OutcomeResult.Success ? null : antResult.ClaimedDoneBeforeStop;
    }

    // Synthesize a FailureHandling for the reference-test failure path.
    // Extracted as a static helper so AB#35's behavior can be unit-tested
    // without spinning up the full Queen + dependency graph. Per ADR-0010,
    // reference-test failures are mechanically-truthful failures and the
    // Healer must see them — the Ant won't emit FailureHandling because
    // its own in-loop verification passed.
    internal static FailureHandling SynthesizeReferenceTestFailure(
        IReadOnlyList<ExecutionLedgerEntry> ledger,
        IReadOnlyList<CriterionResult> augmentedCriteria)
    {
        var failedIds = augmentedCriteria
            .Where(c => c.Status == CriterionStatus.Fail)
            .Select(c => c.CriterionId)
            .ToList();
        var observationPayload = JsonDocument.Parse(
            JsonSerializer.Serialize(new { failedCriteria = failedIds })).RootElement;
        return new FailureHandling(
            StopCondition: StopCondition.VerificationFailed,
            CapturedObservedState: new Observation("v1-reference-tests-failure", observationPayload),
            LastActions: [],
            VerificationFailure: null,
            EnvironmentSnapshotRef: string.Empty,
            LedgerRefs: ledger.Select(e => e.EntryId).ToList(),
            EscalationTarget: "queen",
            HealerCandidate: true);
    }
}

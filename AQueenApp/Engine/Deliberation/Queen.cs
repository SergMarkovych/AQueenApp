using System.Text;
using System.Text.Json;
using AQueen.App.Engine.Ants;
using AQueen.App.Engine.Persistence;
using AQueen.App.Engine.Repair;
using AQueen.Types;
using AQueen.Types.Acceptance;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using AQueen.Types.Serialization;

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

    // v1 has one Ant type; IdeAnt is injected directly. Routing logic (the King
    // role per ADR-0004) becomes a separate component when a second Ant ships.
    public Queen(Planner planner, Critic critic, Healer healer, IExecutionAnt ant, RunStore runStore, IContentStore contentStore, IDiffSnapshotter diffSnapshotter, SemanticGrader semanticGrader, IReferenceTestsRunner referenceTestsRunner, IDomainVerificationRunner domainVerificationRunner)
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
    }

    // The runId is supplied by the caller (the HTTP layer registers a run and
    // returns its id before execution begins, so 202 responses carry the id).
    public async Task<Outcome> RunAsync(Ulid runId, string goal, string workingDir, DomainContext domain, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(goal);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDir);

        // Deliberation: produce and seal the contract.
        var contract = _planner.Plan(goal, workingDir, runId, domain);

        // validate_before_execute gate (AB#530): a sealed-but-invalid contract
        // must never run. Fires BEFORE the contract is persisted and BEFORE the
        // Ant, so an unverifiable contract leaves no run tree and does no work.
        // The throw propagates to RunExecutionService's catch -> runIndex.Fail,
        // which records the run Failed with the concrete violations. No local
        // try/catch here by design — the propagation IS the failure path.
        var violations = ContractValidator.Validate(contract);
        if (violations.Count > 0)
        {
            throw new ContractValidationException(violations);
        }

        await _runStore.WriteContractAsync(contract, ct).ConfigureAwait(false);

        // Runtime adaptive execution: the Ant runs the loop and writes the ledger.
        var antResult = await _ant.RunAsync(contract, ct).ConfigureAwait(false);

        // Phase 2 of ADR-0010: for contracts with ReferenceTestsCheck
        // criteria, materialize the hidden test set into workingDir/tests/
        // and run them. No-op for contracts without reference tests.
        // Runs BEFORE the Critic so the Critic sees the truth-grade results.
        var augmentedCriteria = await _referenceTestsRunner
            .RunAsync(contract, antResult.SuccessCriteria, ct)
            .ConfigureAwait(false);

        // Phase 2 of ADR-0011: route DomainCheck criteria to their domain-pack
        // evaluators (by DomainId) so domain verdicts flow into the same
        // patching + Critic + Outcome path. No-op for contracts without
        // DomainChecks.
        augmentedCriteria = await _domainVerificationRunner
            .RunAsync(contract, augmentedCriteria, antResult.Ledger, ct)
            .ConfigureAwait(false);

        // The reference-tests outcome flips the mechanical result in both
        // directions. Extracted as ApplyReferenceTestPatching for direct
        // test access — see QueenSynthesizeFailureTests.cs.
        var (finalResult, finalFailureHandling) = ApplyReferenceTestPatching(
            antResult.Result, antResult.FailureHandling, augmentedCriteria, antResult.Ledger);

        // Phase 1 of ADR-0009: snapshot the working-dir diff. Computed from
        // the ledger's edit_file actions; last-write-wins per path. Written
        // even when the run failed. Computed ONCE here, BEFORE the Critic so
        // the Critic can see the actual file changes (AB#315) and so the
        // semantic grader below reuses the same snapshot.
        var diffSnapshot = _diffSnapshotter.Compute(runId, antResult.Ledger);
        await _runStore.WriteDiffSnapshotAsync(diffSnapshot, ct).ConfigureAwait(false);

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

        // Repair & learning: the Critic reviews the ledger AND the diff. Layer 1 is
        // the mechanical floor derived from the (augmented) result + success
        // criteria; Layer 2 is an LLM score combined deterministically against the
        // governance threshold (ADR-0015). The diff lets it flag collateral edits
        // unrelated to the failing test (AB#315). The review also yields the
        // born-verified AcceptanceDecision.
        var review = await _critic
            .ReviewAsync(
                contract, antResult.Ledger, finalResult, augmentedCriteria, diffSnapshot,
                new AcceptanceInputs(evidence, evidencePresent, AcceptanceAttempt, AcceptanceMaxAttempts),
                ct)
            .ConfigureAwait(false);
        var verdict = review.Verdict;
        var notes = review.Notes;

        // Phase 2 of ADR-0009: observational semantic grade. Runs only when
        // there's a diff to grade and the mechanical floor is Success — we
        // don't burn an LLM call grading a no-op or a confirmed-failed run.
        // Returns null when skipped; Outcome.SemanticGrade stays null in JSON.
        SemanticGrade? semanticGrade = null;
        string? semanticGradeNotes = null;
        if (diffSnapshot.Entries.Count > 0 && finalResult == OutcomeResult.Success)
        {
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
            Escalation: antResult.Escalation);

        await _runStore.WriteOutcomeAsync(outcome, ct).ConfigureAwait(false);

        // AB#751: persist the acceptance verification record. ledgerEventRef stays
        // null until AB#754 hash-chains it into the durable ledger.
        await _runStore.WriteAcceptanceAsync(review.Decision, runId, ct).ConfigureAwait(false);

        if (finalFailureHandling is { } failure)
        {
            await _healer.HandleAsync(failure, contract, ct).ConfigureAwait(false);
        }

        return outcome;
    }

    // AB#751 (extracted from Queen.RunAsync for direct unit testing): assemble the
    // Evidence Bundle from the run's material artifacts. Each diff entry becomes a
    // Diff artifact referenced by content-hash (never inlined). evidencePresent is
    // true iff at least one material (diff) artifact exists — a run with no file
    // changes gets a single Report artifact so the bundle is schema-valid, but that
    // report alone is NOT evidence and cannot reach 'accepted' (born-verified). The
    // full execution trace is referenced via logsRef.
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

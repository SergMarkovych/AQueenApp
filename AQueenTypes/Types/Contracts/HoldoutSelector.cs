using System.Security.Cryptography;
using System.Text;

namespace AQueen.Types.Contracts;

// AB#783: chooses WHICH criteria are withheld from the producer, per run.
//
// AB#749 built the withholding seam (SuccessCriterion.Holdout,
// ExecutionContract.ProducerVisibleCriteria) and tested it, but nothing in the
// production path ever set Holdout=true -- it appeared only in test fixtures. The
// mechanism was therefore inert: every criterion was producer-visible on every run,
// and the anti reward-hacking property AB#749 exists for was not in effect. This
// type is the missing half.
//
// Rotation, not a fixed set: the withheld subset is derived from a per-run seed, so
// a criterion that is hidden on one run is visible on another. A STATIC holdout set
// decays -- if the same criteria are always the withheld ones they leak through
// repetition (into fixtures, into prompt tuning, into whatever the producer's context
// accumulates across runs) and the property quietly stops holding while every test
// still passes, because the tests only prove THIS contract's holdout was withheld
// from THIS run's prompt.
//
// Deterministic on purpose: selection is a pure function of (seed, criterion ids), so
// a run replays to the identical contract. Nothing here consumes wall-clock time or
// RNG state.
public static class HoldoutSelector
{
    // Machine-checkable = a deterministic oracle exists (spec §9 / ADR-003). Mirrors
    // ContractValidator's list exactly; DomainCheck and unrecognized kinds are NOT
    // oracles, so withholding one hides nothing falsifiable and only starves the
    // producer of context.
    private static bool IsMachineCheckable(SuccessCriterion c)
        => c.Check is ExitCodeCheck or FileUnchangedCheck or ExistingFilesUnchangedCheck or ProductionChangedCheck or ReferenceTestsCheck;

    // Returns criteria with a deterministic subset marked Holdout.
    //
    // holdoutCount <= 0 returns the input UNCHANGED by reference-equal content -- the
    // disabled path must be byte-identical, not "the same but rebuilt", so turning the
    // feature off cannot itself change a contract.
    //
    // Author-marked holdout is preserved and counts toward the total: a contract that
    // already hides a criterion does not get a second one silently added on top.
    public static IReadOnlyList<SuccessCriterion> Apply(
        IReadOnlyList<SuccessCriterion> criteria,
        string seed,
        int holdoutCount)
    {
        ArgumentNullException.ThrowIfNull(criteria);
        ArgumentNullException.ThrowIfNull(seed);

        if (holdoutCount <= 0 || criteria.Count == 0)
        {
            return criteria;
        }

        var alreadyHeld = criteria.Count(c => c.Holdout);
        var wanted = holdoutCount - alreadyHeld;
        if (wanted <= 0)
        {
            return criteria;
        }

        // Eligible = machine-checkable and not already withheld. Carries the ORIGINAL
        // INDEX: selection must be positional, not by Id. Nothing guarantees criterion
        // ids are unique (ContractValidator has no such rule, and ContractCompiler accepts
        // LLM-proposed criteria), and marking by Id withheld every criterion sharing a
        // chosen id -- more than holdoutCount, and with exactly two duplicates it left the
        // producer no visible machine-checkable criterion at all, i.e. the very contract
        // the guard below exists to avoid emitting.
        var eligible = criteria
            .Select((Criterion, Index) => (Criterion, Index))
            .Where(x => IsMachineCheckable(x.Criterion) && !x.Criterion.Holdout)
            .ToList();

        // ContractValidator blocks execution when every machine-checkable criterion is
        // holdout (the producer would have nothing falsifiable to work toward). Leave at
        // least one visible rather than generating a contract the validator will reject:
        // a selector that can produce an invalid contract is a selector that fails at
        // runtime instead of at its own boundary. Every eligible criterion is by
        // definition a currently-visible machine-checkable one, so the cap is simply
        // one fewer than the eligible count.
        var take = Math.Min(wanted, Math.Max(0, eligible.Count - 1));
        if (take == 0)
        {
            return criteria;
        }

        // Rank by digest over (seed || criterionId). Stable for a given seed, and
        // reshuffles wholesale when the seed changes, which is what makes it rotation
        // rather than a permutation of a fixed preference order. Ties break on the
        // original index, so the order is total even when two criteria share an id (their
        // digests are then equal) or on a digest collision.
        var chosen = eligible
            .OrderBy(x => Rank(seed, x.Criterion.Id), StringComparer.Ordinal)
            .ThenBy(x => x.Index)
            .Take(take)
            .Select(x => x.Index)
            .ToHashSet();

        return criteria
            .Select((c, i) => chosen.Contains(i) ? c with { Holdout = true } : c)
            .ToList();
    }

    internal static string Rank(string seed, string criterionId)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(seed + "|" + criterionId));
        return Convert.ToHexString(bytes);
    }
}

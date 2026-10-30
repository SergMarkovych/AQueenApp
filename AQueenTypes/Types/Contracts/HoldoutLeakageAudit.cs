namespace AQueen.Types.Contracts;

// AB#783: answers "did a withheld criterion reach a producer-visible surface?"
//
// The withholding seam (ExecutionContract.ProducerVisibleCriteria) is a filter, and a
// filter only protects the surfaces that call it. Holdout text can still reach the
// producer by other routes -- a tool result that echoes a test name, a recalled memory
// claim from an earlier run where the criterion was visible (rotation makes this a real
// path, not a hypothetical), a fixture file the producer reads. Those surfaces never
// call the filter, so nothing else in the system would notice.
//
// This is deliberately a DETECTOR, not a guard: it reports leaks rather than redacting,
// because silently scrubbing a leaked criterion would hide the fact that a route exists
// and let the real hole stay open.
//
// Any audit that can only ever report "clean" proves nothing. Use it with a planted
// leak as a negative control -- see HoldoutLeakageAuditTests.
public static class HoldoutLeakageAudit
{
    // Criterion ids whose identifying text appears in a producer-visible surface.
    // Empty means no leak DETECTED, which is weaker than no leak: the audit compares
    // literal text and cannot see a paraphrase.
    public static IReadOnlyList<string> FindLeaks(ExecutionContract contract, string producerVisibleSurface)
    {
        ArgumentNullException.ThrowIfNull(contract);
        if (string.IsNullOrEmpty(producerVisibleSurface))
        {
            return [];
        }

        var leaks = new List<string>();
        foreach (var criterion in contract.SuccessCriteria)
        {
            if (!criterion.Holdout)
            {
                continue;
            }

            foreach (var needle in IdentifyingText(criterion))
            {
                // Ordinal + case-insensitive: a prompt that lowercases a test filter is
                // still a leak, and culture-aware comparison on machine text invites
                // locale-dependent misses.
                if (producerVisibleSurface.Contains(needle, StringComparison.OrdinalIgnoreCase))
                {
                    leaks.Add(criterion.Id);
                    break;
                }
            }
        }

        return leaks;
    }

    // Holdout criteria this audit CANNOT check: every identifying string is too short to
    // match on without generating noise, so FindLeaks will report clean for them whether or
    // not they leaked. Without this, a blind spot is indistinguishable from a clean result --
    // the exact failure the planted-leak negative control exists to rule out, reappearing for
    // a subset of criteria. A batch report must state coverage, not just findings.
    public static IReadOnlyList<string> FindUnauditable(ExecutionContract contract)
    {
        ArgumentNullException.ThrowIfNull(contract);

        return contract.SuccessCriteria
            .Where(c => c.Holdout && !IdentifyingText(c).Any())
            .Select(c => c.Id)
            .ToList();
    }

    // The strings that would identify a withheld criterion to the producer. The Id and
    // Description are the obvious ones; the check's command matters more in practice --
    // "dotnet test --filter Hidden" names the target directly even when the criterion id
    // never appears. Short fragments are skipped: a 3-character command would match
    // almost any surface and turn the audit into noise, which is how a detector gets
    // switched off.
    private static IEnumerable<string> IdentifyingText(SuccessCriterion criterion)
    {
        const int minLength = 6;

        if (criterion.Id.Length >= minLength)
        {
            yield return criterion.Id;
        }

        if (criterion.Description.Length >= minLength)
        {
            yield return criterion.Description;
        }

        var command = criterion.Check switch
        {
            ExitCodeCheck e => e.Command,
            FileUnchangedCheck f => f.Glob,
            ExistingFilesUnchangedCheck x => x.Glob,
            _ => null,
        };

        if (command is not null && command.Length >= minLength)
        {
            yield return command;
        }
    }
}

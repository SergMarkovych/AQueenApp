namespace AQueen.Types.Contracts;

public static class CriterionVerifiability
{
    public static bool IsBornVerifiable(SuccessCriterion criterion)
    {
        ArgumentNullException.ThrowIfNull(criterion);
        return criterion.ProseOnly || HasExecutableCheck(criterion.Check);
    }

    public static bool HasExecutableCheck(CheckSpec check) => check switch
    {
        ExitCodeCheck e => !string.IsNullOrWhiteSpace(e.Command),
        FileUnchangedCheck f => !string.IsNullOrWhiteSpace(f.Glob),
        ExistingFilesUnchangedCheck x => !string.IsNullOrWhiteSpace(x.Glob),
        ProductionChangedCheck p => !string.IsNullOrWhiteSpace(p.TestGlob),
        ReferenceTestsCheck r => !string.IsNullOrWhiteSpace(r.Source) && !string.IsNullOrWhiteSpace(r.Command),
        DomainCheck d => !string.IsNullOrWhiteSpace(d.DomainId) && !string.IsNullOrWhiteSpace(d.RuleId),
        _ => false,
    };

    public static IReadOnlyList<SuccessCriterion> UnverifiableUnflagged(IEnumerable<SuccessCriterion> criteria)
    {
        ArgumentNullException.ThrowIfNull(criteria);
        return criteria.Where(c => !IsBornVerifiable(c)).ToList();
    }
}

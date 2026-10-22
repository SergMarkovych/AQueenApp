namespace AQueen.App.Engine.Deliberation;

// ADR-0022 Phase 4: the tests the working dir has, for the compiler's --filter checks.
// Listed false means the listing failed or timed out; Tests is then empty.
public sealed record KnownTestsListing(bool Listed, IReadOnlyList<string> Tests, string Failure)
{
    public static KnownTestsListing Unavailable(string failure) => new(false, [], failure);
}

public interface IKnownTestsLister
{
    // cap bounds the listing below the criterion-run timeout (e.g. the shadow's own envelope).
    Task<KnownTestsListing> ListAsync(string testCommand, string workingDir, TimeSpan? cap, CancellationToken ct);
}

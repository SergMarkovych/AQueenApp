namespace AQueen.App.Engine.Repair;

// AB#818: decides whether a reference-test source may be copied into a working dir
// and its command run. Checked when the Planner reads aqueen-fixture.json and again
// by ReferenceTestsRunner right before it copies and starts anything, so a contract
// from any producer goes through the same gate.
public interface IReferenceTestsPolicy
{
    // False when ReferenceTests:HoldoutRoots is empty: every request is refused.
    bool IsEnabled { get; }

    IReadOnlyList<string> HoldoutRoots { get; }

    IReadOnlyList<string> AllowedCommands { get; }

    ReferenceTestsVerdict Evaluate(string source, string command, string workingDir);
}

// What may run: the resolved source directory, and the command split into the
// executable and its arguments (never passed through a shell).
public sealed record ReferenceTestsInvocation(string Source, string Executable, IReadOnlyList<string> Arguments);

// Exactly one of Invocation / Refusal is set.
public sealed record ReferenceTestsVerdict(ReferenceTestsInvocation Invocation, string Refusal)
{
    public bool IsAllowed => Invocation is not null;

    public static ReferenceTestsVerdict Allow(ReferenceTestsInvocation invocation)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        return new ReferenceTestsVerdict(invocation, null);
    }

    public static ReferenceTestsVerdict Refuse(string refusal)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(refusal);
        return new ReferenceTestsVerdict(null, refusal);
    }
}

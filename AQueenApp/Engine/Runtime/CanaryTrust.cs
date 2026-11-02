using AQueen.Types.Contracts;

namespace AQueen.App.Engine.Runtime;

// AB#885: the files whose test attributes the assertion canary takes as the suite's own. A contract
// that is not add-only trusts its frozen files (FileUnchangedCheck globs, AssertionCanary.
// TrustedGlob), as before. An add-only contract freezes its existing tests against the run-start
// snapshot instead (ExistingFilesUnchangedCheck), so it trusts exactly the snapshot files whose
// bytes in the canary's copy still hash as they did at run start; a file the run created or
// changed is never trusted, and neither is the suite's own Assert. Without the snapshot it trusts
// nothing (fail closed). AB#891: an add-only run with the assembly check also carries its gate
// (Hooks), so the canary reads its build against run start and trusts an unchanged type, the
// suite's own Assert included, only when it is bound as it was then.
internal sealed class CanaryTrust
{
    private const string NoSnapshot = "the run-start snapshot of the tests is not available";

    private CanaryTrust(string glob, IReadOnlyDictionary<string, string> runStartHashes, string unavailable, AssemblyHookGate hooks = null)
    {
        Glob = glob;
        RunStartHashes = runStartHashes;
        Unavailable = unavailable;
        Hooks = hooks;
    }

    public static CanaryTrust None { get; } = new(null, null, null);

    // The frozen files of a contract that is not add-only, comma-joined; null for none.
    public string Glob { get; }

    // Add-only: the run-start content hash of each snapshot file by its exact relative path.
    public IReadOnlyDictionary<string, string> RunStartHashes { get; }

    // Add-only without a snapshot: why no file is trusted.
    public string Unavailable { get; }

    // AB#891: the add-only run's assembly check, null when it has none.
    public AssemblyHookGate Hooks { get; }

    public bool IsRunStart => RunStartHashes is not null || Unavailable is not null;

    public static CanaryTrust FromGlob(string glob) => glob is null ? None : new CanaryTrust(glob, null, null);

    public static CanaryTrust FromRunStart(TestEditSnapshot snapshot)
        => snapshot is null ? new CanaryTrust(null, null, NoSnapshot) : new CanaryTrust(null, snapshot.FileHashes, null);

    // snapshot: the add-only run's run-start snapshot as the journal holds it, null when absent.
    public static CanaryTrust For(ExecutionContract contract, TestEditSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(contract);
        return TestEditRules.RootsOf(contract) is null
            ? FromGlob(AssertionCanary.TrustedGlob(contract))
            : FromRunStart(snapshot);
    }

    // AB#891: this trust with the run's assembly check; only a run-start (add-only) trust takes
    // one, so a contract that is not add-only grades as before.
    public CanaryTrust WithHooks(AssemblyHookGate hooks)
        => hooks is null || !IsRunStart ? this : new CanaryTrust(Glob, RunStartHashes, Unavailable, hooks);
}

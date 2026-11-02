using AQueen.App.Business.Run;
using AQueen.App.Engine.ModelGateway;
using AQueen.App.Engine.Persistence;

namespace AQueen.App.Cli;

// ADR-0024 D3: the owner-run ledger-key verbs, dispatched from Program.Main before any host
// is built. scripts/migrate-ledger-key.ps1 is the wrapper the owner runs.
//   ledger-key migrate [--runs-root <dir>] [--allow-no-ledger]
//   ledger-key init    [--runs-root <dir>]
// Exit codes: 0 done (or already done), 1 aborted with nothing deleted, 2 bad usage.
// Output never contains a key value.
public static class LedgerKeyCommand
{
    public const string Verb = "ledger-key";

    private const string Usage =
        "Usage: AQueenApp ledger-key migrate [--runs-root <dir>] [--allow-no-ledger]\n"
        + "       AQueenApp ledger-key init [--runs-root <dir>]\n"
        + "--runs-root defaults to the host's runs root: Runs:Root when configured, else ./runs.";

    public static bool IsInvocation(string[] args)
        => args is { Length: > 0 } && string.Equals(args[0], Verb, StringComparison.Ordinal);

    // AB#820: defaultRunsRoot is the host's one runs root (RunsRootPath), used when --runs-root is absent.
    public static async Task<int> RunAsync(
        string[] args, RunsRootPath defaultRunsRoot, IHostSecretStore store, IUserEnvironmentVariables userEnvironment, TextWriter output, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(defaultRunsRoot);
        ArgumentNullException.ThrowIfNull(output);

        if (!TryParse(args, defaultRunsRoot, out var action, out var runsRoot, out var allowNoLedger, out var error))
        {
            await output.WriteLineAsync(error.AsMemory(), ct).ConfigureAwait(false);
            await output.WriteLineAsync(Usage.AsMemory(), ct).ConfigureAwait(false);
            return 2;
        }

        var migration = new LedgerKeyMigration(store, userEnvironment);
        var result = string.Equals(action, "init", StringComparison.Ordinal)
            ? await migration.InitializeAsync(runsRoot, ct).ConfigureAwait(false)
            : await migration.MigrateAsync(runsRoot, allowNoLedger, ct).ConfigureAwait(false);

        await output.WriteLineAsync($"{result.Outcome}: {result.Message}".AsMemory(), ct).ConfigureAwait(false);
        return result.Outcome == LedgerKeyMigrationOutcome.Aborted ? 1 : 0;
    }

    private static bool TryParse(
        string[] args, RunsRootPath defaultRunsRoot, out string action, out string runsRoot, out bool allowNoLedger, out string error)
    {
        action = args.Length > 1 ? args[1] : null;
        runsRoot = defaultRunsRoot.Real;
        allowNoLedger = false;
        error = null;

        if (action is not ("migrate" or "init"))
        {
            error = $"Unknown or missing action '{action}'.";
            return false;
        }

        for (var i = 2; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--runs-root" when i + 1 < args.Length && !string.IsNullOrWhiteSpace(args[i + 1]):
                    runsRoot = Path.GetFullPath(args[++i]);
                    break;
                case "--allow-no-ledger" when string.Equals(action, "migrate", StringComparison.Ordinal):
                    allowNoLedger = true;
                    break;
                default:
                    error = $"Unexpected argument '{args[i]}'.";
                    return false;
            }
        }

        return true;
    }
}

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AQueen.App.Engine.ModelGateway;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;

namespace AQueen.App.Engine.Persistence;

public enum LedgerKeyMigrationOutcome
{
    Migrated,
    AlreadyMigrated,
    Initialized,
    Aborted,
}

// Messages name sources, paths and run ids. They never carry a key value.
public sealed record LedgerKeyMigrationResult(LedgerKeyMigrationOutcome Outcome, string Message);

// ADR-0024 D3: the owner-run move of the ledger HMAC key out of the User environment
// (HKCU) into the host-only store. Order is load-bearing:
//   1. read the key from the User variable;
//   2. write it to the store (never overwriting a different stored key);
//   3. re-verify EVERY chained ledger with the key READ BACK FROM THE STORE;
//   4. only then delete the User variable.
// Any failure before step 4 deletes nothing and rolls back a store entry this run created,
// so the host is left as it was found. Idempotent: a re-run after success verifies and
// reports AlreadyMigrated; a re-run after a stop between steps 2 and 4 finishes the job.
public sealed class LedgerKeyMigration(IHostSecretStore store, IUserEnvironmentVariables userEnvironment)
{
    private const string Name = HmacLedgerChainSigner.KeyName;
    private const int GeneratedKeyBytes = 32;

    public async Task<LedgerKeyMigrationResult> MigrateAsync(string runsRoot, bool allowNoLedger, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(runsRoot);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(userEnvironment);

        var legacy = userEnvironment.Get(Name);
        var hasLegacy = !string.IsNullOrEmpty(legacy);
        var stored = await store.ReadAsync(Name, ct).ConfigureAwait(false);
        var storeHadKey = !string.IsNullOrEmpty(stored);

        if (!hasLegacy && !storeHadKey)
        {
            return Aborted(
                $"No ledger key to migrate: neither the {Name} User variable nor the host-only store ({store.Location}) holds one. "
                + "On a new host, run 'ledger-key init'.");
        }

        if (hasLegacy && storeHadKey && !SameKey(legacy, stored))
        {
            return Aborted(
                $"The host-only store ({store.Location}) already holds a DIFFERENT ledger key than the {Name} User variable. "
                + "Nothing was changed. Find out which key signed the existing ledgers before removing either copy.");
        }

        var wroteStore = false;
        var keep = false;
        try
        {
            if (!storeHadKey)
            {
                await store.WriteAsync(Name, legacy, ct).ConfigureAwait(false);
                wroteStore = true;
                var readBack = await store.ReadAsync(Name, ct).ConfigureAwait(false);
                if (!SameKey(legacy, readBack))
                {
                    return Aborted($"The host-only store ({store.Location}) did not return the key it was given. Nothing was deleted.");
                }
            }

            var verification = await VerifyAllChainedLedgersAsync(runsRoot, ct).ConfigureAwait(false);
            if (verification.Failure is not null)
            {
                return Aborted($"{verification.Failure} Nothing was deleted; the {Name} User variable is unchanged.");
            }

            if (verification.Ledgers == 0 && !allowNoLedger)
            {
                return Aborted(
                    $"No chained ledger under {runsRoot} to re-verify the stored key against. Nothing was deleted. Pass the host's "
                    + "runs root with --runs-root, or --allow-no-ledger if this host has never written a chained ledger.");
            }

            keep = true;
            var evidence = verification.Ledgers == 0
                ? "no chained ledger exists (--allow-no-ledger); the store round-trip matched"
                : $"all {verification.Ledgers} chained ledgers under {runsRoot} ({verification.Entries} entries) verify with the stored key";

            if (!hasLegacy)
            {
                return new LedgerKeyMigrationResult(
                    LedgerKeyMigrationOutcome.AlreadyMigrated,
                    $"Already migrated: the key is in the host-only store ({store.Location}), there is no {Name} User variable, and {evidence}.");
            }

            userEnvironment.Remove(Name);
            if (!string.IsNullOrEmpty(userEnvironment.Get(Name)))
            {
                return Aborted(
                    $"The key is in the host-only store ({store.Location}) and {evidence}, but deleting the {Name} User variable failed. "
                    + "Re-run the migration.");
            }

            return new LedgerKeyMigrationResult(
                LedgerKeyMigrationOutcome.Migrated,
                $"Migrated: the key is in the host-only store ({store.Location}), {evidence}, and the {Name} User variable is deleted. "
                + "Restart shells and tools started before now: they still hold the old copy in their environment.");
        }
        finally
        {
            if (wroteStore && !keep)
            {
                await store.RemoveAsync(Name, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    // A new host: generate a key straight into the store, so no User variable is ever created.
    // Refused when any existing key or chained ledger exists, because a new key would orphan
    // every existing chain.
    public async Task<LedgerKeyMigrationResult> InitializeAsync(string runsRoot, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(runsRoot);

        if (store.Contains(Name))
        {
            return new LedgerKeyMigrationResult(
                LedgerKeyMigrationOutcome.AlreadyMigrated,
                $"The host-only store ({store.Location}) already holds the ledger key. Nothing was changed.");
        }

        if (!string.IsNullOrEmpty(userEnvironment.Get(Name)))
        {
            return Aborted($"The {Name} User variable already holds a ledger key. Run 'ledger-key migrate' to move it; init would orphan its ledgers.");
        }

        if ((await ChainedLedgersAsync(runsRoot, stopAtFirst: true, ct).ConfigureAwait(false)) is [var runId, ..])
        {
            return Aborted(
                $"A chained ledger already exists under {runsRoot} (run {runId.Value}); a new key would make it unverifiable. "
                + "Find the key that signed it and migrate that one.");
        }

        var bytes = RandomNumberGenerator.GetBytes(GeneratedKeyBytes);
        try
        {
            await store.WriteAsync(Name, Convert.ToBase64String(bytes), ct).ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }

        return new LedgerKeyMigrationResult(
            LedgerKeyMigrationOutcome.Initialized,
            $"Generated a new ledger key into the host-only store ({store.Location}). No User variable was created.");
    }

    // Verifies EVERY chained ledger under the runs root with the key read back from the store.
    // Not one ledger picked by write time: run code could plant a ledger chained with its own
    // key, put that key in HKCU and give the plant the newest mtime. Every real ledger then
    // fails under the planted key, so the migration aborts.
    private async Task<(int Ledgers, int Entries, string Failure)> VerifyAllChainedLedgersAsync(string runsRoot, CancellationToken ct)
    {
        // The signer reads the key back from the store only; the environment is refused.
        var fromStore = new RunStore(runsRoot, new HmacLedgerChainSigner(
            new HostSecretProvider(store, refuseEnvironment: true, new EnvVarSecretProvider())));
        var ledgers = 0;
        var entries = 0;
        var failed = new List<string>();
        string firstFailure = null;

        foreach (var runId in await ChainedLedgersAsync(runsRoot, stopAtFirst: false, ct).ConfigureAwait(false))
        {
            try
            {
                // AB#888: both chain formats, since a ledger signed before AB#888 proves the key as well.
                var verified = await fromStore.ReadLedgerForKeyCheckAsync(runId, ct).ConfigureAwait(false);
                ledgers++;
                entries += verified.Count;
            }
            catch (LedgerChainVerificationException ex)
            {
                failed.Add(runId.Value);
                firstFailure ??= ex.Message;
            }
        }

        if (failed.Count > 0)
        {
            return (ledgers, entries, $"{failed.Count} of {failed.Count + ledgers} chained ledgers under {runsRoot} do not verify with the "
                + $"stored key (runs {string.Join(", ", failed.Take(5))}{(failed.Count > 5 ? ", ..." : string.Empty)}; first: {firstFailure}).");
        }

        return (ledgers, entries, null);
    }

    // Run dirs in ULID order. Legacy (unchained) and unreadable ledgers prove nothing about the
    // key, so they are skipped.
    private static async Task<IReadOnlyList<Ulid>> ChainedLedgersAsync(string runsRoot, bool stopAtFirst, CancellationToken ct)
    {
        var chained = new List<Ulid>();
        if (!Directory.Exists(runsRoot))
        {
            return chained;
        }

        var unverified = new RunStore(runsRoot);
        var runIds = Directory.EnumerateDirectories(runsRoot)
            .Where(directory => File.Exists(Path.Combine(directory, "ledger.jsonl")))
            .Select(directory => Ulid.TryParse(Path.GetFileName(directory), out var runId) ? runId : (Ulid?)null)
            .Where(runId => runId is not null)
            .Select(runId => runId.Value)
            .OrderBy(runId => runId.Value, StringComparer.Ordinal)
            .ToList();

        foreach (var runId in runIds)
        {
            ct.ThrowIfCancellationRequested();
            IReadOnlyList<ExecutionLedgerEntry> entries;
            try
            {
                entries = await unverified.ReadLedgerAsync(runId, ct).ConfigureAwait(false);
            }
            catch (JsonException)
            {
                continue;
            }

            if (entries.Any(entry => entry.EntryHmac is not null))
            {
                chained.Add(runId);
                if (stopAtFirst)
                {
                    break;
                }
            }
        }

        return chained;
    }

    private static bool SameKey(string expected, string actual)
        => actual is not null
            && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(actual));

    private static LedgerKeyMigrationResult Aborted(string message) => new(LedgerKeyMigrationOutcome.Aborted, message);
}

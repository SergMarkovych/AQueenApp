using System.Globalization;

namespace AQueen.App.Data.Host
{
    // AB#888: the moment this host first started a build that writes run-bound ledger chains,
    // recorded once in the database and never changed. Every run row created at or after it was
    // created by such a build, so a legacy (run-independent) chain in its directory was put there:
    // it is never read as legacy. Only rows created before it may take the legacy path.
    public static class LedgerRunBoundCutover
    {
        public const string Key = "ledger-run-bound-cutover";

        // Records now as the cutover unless one is recorded, and returns the recorded one. A value
        // that does not parse fails loud: guessing a cutover would decide which runs are trusted.
        public static DateTimeOffset EnsureRecorded(IHostMetadataStore store, TimeProvider clock)
        {
            ArgumentNullException.ThrowIfNull(store);
            ArgumentNullException.ThrowIfNull(clock);
            var stored = store.GetOrAdd(Key, clock.GetUtcNow().ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
            if (!DateTimeOffset.TryParseExact(stored, "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var cutover))
            {
                throw new InvalidOperationException(
                    $"Host metadata '{Key}' holds '{stored}', which is not a round-trip timestamp. Refusing to guess the run-bound ledger cutover.");
            }

            return cutover;
        }
    }
}

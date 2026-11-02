using AQueen.App.Data.Host;
using AQueen.App.Engine.Persistence;
using AQueen.Types.Ids;

namespace AQueen.App.Data.Runs
{
    // AB#888: a run may take the legacy ledger path only when its row exists and was created
    // before the recorded cutover. The cutover is write-once, so it is read once per instance;
    // a failed read is not cached and is retried on the next call.
    public sealed class RunIndexLegacyLedgerGate : ILegacyLedgerGate
    {
        private readonly IRunIndex _runIndex;
        private readonly Lazy<DateTimeOffset> _cutover;

        public RunIndexLegacyLedgerGate(IRunIndex runIndex, IHostMetadataStore metadata, TimeProvider clock)
        {
            ArgumentNullException.ThrowIfNull(runIndex);
            ArgumentNullException.ThrowIfNull(metadata);
            ArgumentNullException.ThrowIfNull(clock);
            _runIndex = runIndex;
            _cutover = new Lazy<DateTimeOffset>(() => LedgerRunBoundCutover.EnsureRecorded(metadata, clock), LazyThreadSafetyMode.PublicationOnly);
        }

        public bool AllowsLegacy(Ulid runId)
            => _runIndex.Get(runId.Value) is { } record && record.CreatedAt < _cutover.Value;
    }
}

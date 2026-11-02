using AQueen.App.BackgroundTasks;
using AQueen.App.Data.Projects;
using AQueen.App.Data.Runs;
using AQueen.App.Engine.Persistence;
using AQueen.Types.Configurations;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AQueen.Tests.TestBase
{
    // ADR-0021 D3: the real RunPauseService over a test index, for facades and consumers
    // whose tests do not pause runs. The working tree fingerprint is a settable fixed
    // value, so a test decides whether the tree "changed".
    internal static class PauseServices
    {
        public static RunPauseService For(
            IRunIndex index,
            RunStore runStore = null,
            RunQueue queue = null,
            IWorkingTreeFingerprint fingerprint = null,
            IRunCompletionNotifier notifier = null,
            IProjectStore projects = null,
            TimeProvider clock = null,
            IRunBindingStore bindings = null,
            RunResumptionOptions resumption = null)
            => new(
                index,
                runStore ?? new RunStore(Path.GetTempPath()),
                queue ?? new RunQueue(),
                projects ?? new InMemoryProjectStore(TimeProvider.System),
                fingerprint ?? new FixedFingerprint(),
                notifier ?? CompletionNotifiers.None,
                bindings ?? new InMemoryRunBindingStore(TimeProvider.System),
                clock ?? TimeProvider.System,
                Options.Create(resumption ?? new RunResumptionOptions()),
                NullLogger<RunPauseService>.Instance);
    }

    internal sealed class FixedFingerprint(string value = "tree-1") : IWorkingTreeFingerprint
    {
        public string Value { get; set; } = value;

        // When set, ComputeAsync fails with it (a fault the real fingerprint never surfaces).
        public Exception Fault { get; set; }

        // AB#879: the owner-facing cause reported with a null Value.
        public string Refusal { get; set; }

        public Task<string> ComputeAsync(string workingDir, CancellationToken ct)
            => Fault is null ? Task.FromResult(Value) : Task.FromException<string>(Fault);

        public Task<WorkingTreeFingerprintResult> ComputeWithReasonAsync(string workingDir, CancellationToken ct)
            => Fault is null ? Task.FromResult(new WorkingTreeFingerprintResult(Value, Value is null ? Refusal : null)) : Task.FromException<WorkingTreeFingerprintResult>(Fault);
    }
}

using AQueen.App.Engine.Deliberation;
using AQueen.Types.Contracts;
using AQueen.Types.Ids;

namespace AQueen.Tests.TestBase
{
    // ADR-0022 Phase 3: for Queens built with the default ContractCompiler:Mode (Off), which
    // never call the shadow.
    internal sealed class NoCompilerShadow : IContractCompilerShadow
    {
        public static NoCompilerShadow Instance { get; } = new();

        public Task ObserveAsync(Ulid runId, string goal, string workingDir, DomainContext domain, ExecutionContract planContract, CancellationToken ct)
            => Task.CompletedTask;
    }

    // ADR-0022 Phase 4: for Queens built with Mode Off or Shadow, which never compile live. A
    // call means the Queen took the Live branch it was not configured for, so it fails loud.
    internal sealed class NoLiveCompiler : IContractCompilerLive
    {
        public static NoLiveCompiler Instance { get; } = new();

        public Task<ExecutionContract> CompileAsync(Ulid runId, string goal, string workingDir, DomainContext domain, bool replayOnly, CancellationToken ct)
            => throw new InvalidOperationException("this Queen is not configured for ContractCompiler:Mode=Live");
    }

    // ADR-0022 Phase 4: a scripted test listing. The parameterless form lists no tests, so a
    // compile with no --filter criterion behaves as before.
    internal sealed class FixedTestsLister : IKnownTestsLister
    {
        private readonly KnownTestsListing _listing;
        private readonly List<string> _commands = [];

        public FixedTestsLister(params string[] tests)
            : this(new KnownTestsListing(true, tests, null))
        {
        }

        public FixedTestsLister(KnownTestsListing listing) => _listing = listing;

        public IReadOnlyList<string> Commands
        {
            get { lock (_commands) { return [.. _commands]; } }
        }

        public Task<KnownTestsListing> ListAsync(string testCommand, string workingDir, TimeSpan? cap, CancellationToken ct)
        {
            lock (_commands)
            {
                _commands.Add(testCommand);
            }
            return Task.FromResult(_listing);
        }
    }
}

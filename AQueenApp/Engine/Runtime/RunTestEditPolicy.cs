using AQueen.App.Engine.Ants.Ide;
using AQueen.App.Engine.Deliberation;
using AQueen.Types.Configurations;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using Microsoft.Extensions.Options;

namespace AQueen.App.Engine.Runtime;

// ADR-0025 AD-1: add-only tests only for an "Add a feature" run while FeatureTasks:Enabled is on;
// AB#913: a "Clean up code" run gets frozen tests, none added.
// Read on every call, so turning the flag off freezes the test roots of every run at its next
// write, resumed ones included (the kill switch, D8). The task-kind source (the run index) is
// read only while the flag is on, so the flag-off path never touches it.
public sealed class RunTestEditPolicy : ITestEditPolicy
{
    private readonly Lazy<IRunTaskKindSource> _taskKinds;
    private readonly IOptions<FeatureTasksOptions> _options;

    public RunTestEditPolicy(IRunTaskKindSource taskKinds, IOptions<FeatureTasksOptions> options)
        : this(() => taskKinds, options)
    {
        ArgumentNullException.ThrowIfNull(taskKinds);
    }

    // DI: the run index belongs to the run infrastructure, which the engine's own graph does not
    // need in order to build a Planner.
    public RunTestEditPolicy(Func<IRunTaskKindSource> taskKinds, IOptions<FeatureTasksOptions> options)
    {
        ArgumentNullException.ThrowIfNull(taskKinds);
        ArgumentNullException.ThrowIfNull(options);
        _taskKinds = new Lazy<IRunTaskKindSource>(taskKinds);
        _options = options;
    }

    public TestEditPolicy For(Ulid runId, TestEditPolicy requested)
        => KindFor(runId) switch
        {
            TaskKind.AddFeature => TestEditPolicy.AddOnlyInTestRoots,
            TaskKind.Refactor => TestEditPolicy.Frozen,
            _ => requested == TestEditPolicy.AddOnlyInTestRoots ? TestEditPolicy.Frozen : requested,
        };

    public TaskKind KindFor(Ulid runId)
    {
        if (!_options.Value.Enabled)
        {
            return TaskKind.FixBug;
        }
        var kind = _taskKinds.Value.KindFor(runId);
        return kind is TaskKind.AddFeature or TaskKind.Refactor ? kind : TaskKind.FixBug;
    }

    public TestPathClass Classify(ExecutionContract contract, TestEditSnapshot snapshot, string relativePath)
    {
        ArgumentNullException.ThrowIfNull(contract);
        return TestEditRules.Classify(contract, snapshot, relativePath, AddOnlyAllowed(contract.RunId));
    }

    public bool AllowsNewTests(ExecutionContract contract)
    {
        ArgumentNullException.ThrowIfNull(contract);
        return TestEditRules.RootsOf(contract) is not null && AddOnlyAllowed(contract.RunId);
    }

    public string TestHookViolation(ExecutionContract contract, TestEditSnapshot snapshot, string relativePath, string content)
        => TestEditRules.TestHookViolation(contract, snapshot, relativePath, content);

    private bool AddOnlyAllowed(Ulid runId) => KindFor(runId) == TaskKind.AddFeature;
}

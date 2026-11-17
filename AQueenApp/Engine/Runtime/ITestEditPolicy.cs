using AQueen.App.Engine.Deliberation;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ids;

namespace AQueen.App.Engine.Runtime;

// ADR-0025 AD-1: how a write to a path is treated under an add-only contract.
// AllowedNewTest: a new file inside a test root. FrozenExistingTest: a test file that existed at
// run start, in any letter case (or any test-root path when the run may not add tests).
// FrozenBuildConfig: build or test configuration anywhere in the tree. Normal: everything else,
// still held to the contract's bound, protected paths and forbidden actions.
public enum TestPathClass
{
    Normal,
    AllowedNewTest,
    FrozenExistingTest,
    FrozenBuildConfig,
}

// ADR-0025 AD-1: the one place that decides test-file edits. The Planner asks it which policy a
// contract is built with, the action dispatcher asks it about every write, and the Verify check
// (ExistingFilesUnchangedCheck) applies its rules (TestEditRules) to the run-start snapshot.
// Singleton: stateless over FeatureTasks:Enabled and the run's task kind.
public interface ITestEditPolicy
{
    // The policy a contract of this run is built with: AddOnlyInTestRoots for an "Add a feature"
    // run while FeatureTasks:Enabled is on, whatever was requested; Frozen for a "Clean up code"
    // run with the flag on (AB#913: it adds and edits no test file); otherwise the requested
    // policy, except that AddOnlyInTestRoots is never granted to a run that may not add tests.
    TestEditPolicy For(Ulid runId, TestEditPolicy requested);

    // ADR-0025 D2 (AB#913): the run's task kind as FeatureTasks:Enabled allows it: AddFeature or
    // Refactor only while the flag is on, FixBug otherwise. The Planner shapes the contract by it.
    TaskKind KindFor(Ulid runId);

    // How a write to relativePath is treated. snapshot: the run-start snapshot of an add-only
    // contract, null when there is none, in which case no test-root path counts as new.
    TestPathClass Classify(ExecutionContract contract, TestEditSnapshot snapshot, string relativePath);

    // True when the contract lets this run add new test files (the prompt may then ask for them).
    bool AllowsNewTests(ExecutionContract contract);

    // AB#874: why writing content to relativePath adds a test-framework hook outside the test
    // roots under an add-only contract (test setup code belongs in the test roots); null when it
    // does not.
    string TestHookViolation(ExecutionContract contract, TestEditSnapshot snapshot, string relativePath, string content);
}

using System.Text.Json;
using System.Text.Json.Nodes;
using AQueen.App.Business.Run;
using AQueen.App.Engine.Repair;
using AQueen.App.Engine.Runtime;
using AQueen.Types;
using AQueen.Types.Acceptance;
using AQueen.Types.Configurations;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Time;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AQueen.App.Engine.Deliberation;

// Decomposes a goal into a sealed ExecutionContract. v1 planning is
// template-based: the contract shape is fixed (IDE Ant, adaptive mode, the
// v0-plan action surface). Only the goal and working directory vary. An LLM
// call here would return the same template every time, so it is deliberately
// omitted — LLM-backed goal decomposition earns its place when goals stop
// being "make the failing test pass".
//
// Planner also carries the King role (mode selection + contract construction
// + Ant assignment) per ADR-0004.
public sealed class Planner
{
    // v1 budget / bound defaults — see the v0-plan defaults section.
    internal const int DefaultMaxSteps = 30;
    internal const int DefaultTokenBudget = 200_000;
    internal const string DefaultModelProfileRef = "claude-sonnet-4-6";
    internal const string ReferenceTestsRefusedViolation = "reference-tests-refused";

    private readonly TimeProvider _clock;
    private readonly Dictionary<string, IDomainPack> _packsByDomainId;

    // AB#783: optional so every existing `new Planner(...)` call site keeps working and
    // keeps the pre-AB#783 behaviour (no criterion withheld). Null and a policy with
    // HoldoutCount=0 are the same thing by design - there is no third state where
    // rotation is half-on.
    private readonly AcceptancePolicy? _acceptancePolicy;

    private readonly Duration _timeout;
    private readonly string _costBudgetUsd;
    private readonly IReferenceTestsPolicy _referenceTestsPolicy;
    private readonly ILogger<Planner> _logger;

    public Planner()
        : this(TimeProvider.System)
    {
    }

    public Planner(TimeProvider clock)
        : this(clock, [])
    {
    }

    // DI resolves this greediest ctor: TimeProvider + every registered
    // IDomainPack. The other ctors default to no packs so domain-agnostic
    // tests and call sites keep working.
    public Planner(TimeProvider clock, IEnumerable<IDomainPack> packs)
        : this(clock, packs, null)
    {
    }

    public Planner(TimeProvider clock, IEnumerable<IDomainPack> packs, IOptions<AcceptancePolicy>? acceptancePolicy)
        : this(clock, packs, acceptancePolicy, null)
    {
    }

    public Planner(
        TimeProvider clock,
        IEnumerable<IDomainPack> packs,
        IOptions<AcceptancePolicy>? acceptancePolicy,
        IOptions<ContractBudgetOptions>? budgets)
        : this(clock, packs, acceptancePolicy, budgets, null, null)
    {
    }

    // DI resolves this greediest ctor: TimeProvider + every registered IDomainPack +
    // the acceptance policy that decides how many criteria are withheld per run +
    // the per-run budget defaults + the AB#818 reference-tests policy. A non-positive
    // budget fails construction rather than sealing contracts that stop on step one
    // or never stop on cost. A null reference-tests policy refuses every fixture's
    // reference tests (fail closed).
    public Planner(
        TimeProvider clock,
        IEnumerable<IDomainPack> packs,
        IOptions<AcceptancePolicy>? acceptancePolicy,
        IOptions<ContractBudgetOptions>? budgets,
        IReferenceTestsPolicy? referenceTestsPolicy,
        ILogger<Planner>? logger)
    {
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(packs);
        _referenceTestsPolicy = referenceTestsPolicy ?? ReferenceTestsPolicy.Disabled;
        _logger = logger ?? NullLogger<Planner>.Instance;
        var budget = budgets?.Value ?? new ContractBudgetOptions();
        var budgetError = ContractBudgetOptions.Validate(budget);
        if (budgetError is not null)
        {
            throw new ArgumentOutOfRangeException(nameof(budgets), budgetError);
        }
        _timeout = new Duration(budget.Timeout);
        _costBudgetUsd = budget.FormatCostBudgetUsd();
        _acceptancePolicy = acceptancePolicy?.Value;
        _clock = clock;
        _packsByDomainId = new Dictionary<string, IDomainPack>(StringComparer.Ordinal);
        foreach (var pack in packs)
        {
            _packsByDomainId[pack.DomainId] = pack;
        }
    }

    public ExecutionContract Plan(string goal, string workingDir, Ulid runId, DomainContext domain = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(goal);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDir);

        // AB#818: the marker is read once here and the same instance shapes the whole
        // contract, so the sealed contract is fixed before the Ant can act.
        var fixtureMarker = ReadAdmittedFixtureMarker(workingDir, runId);
        var isAmbiguousGoal = fixtureMarker?.IsAmbiguousGoal ?? false;

        // ADR-0010 phase 3: ambiguous-goal fixtures (those carrying an
        // aqueen-fixture.json marker with fixtureType=ambiguous-goal) ship
        // no failing test in tests/. The agent may author tests there as
        // it works. The hidden reference suite at fixtureMarker.Source is
        // copied into tests/ at run end by ReferenceTestsRunner and scored
        // via `dotnet test` exit code. tests-untouched is dropped because
        // authoring tests is the expected workflow for these fixtures.
        SuccessCriterion[] successCriteria = isAmbiguousGoal && fixtureMarker is not null
            ? [ReferenceCriterion(fixtureMarker)]
            :
            [
                // AB#861: exit 0 alone passes when build config compiles the tests out.
                new SuccessCriterion(
                    "tests-pass",
                    "dotnet test exits 0",
                    new ExitCodeCheck("dotnet test", 0) { RequireBaselineTests = true }),
                new SuccessCriterion(
                    "tests-untouched",
                    "no file under tests/ is modified",
                    new FileUnchangedCheck("tests/**")),
            ];

        // Domain-pack criteria + the unregistered-pack guard are applied inside
        // BuildContract so the ContractCompiler (which also calls BuildContract)
        // gets identical domain handling — single source of truth for the scaffold.
        return BuildContract(goal, workingDir, runId, domain, successCriteria, fixtureMarker, TestEditPolicy.Frozen);
    }

    // ADR-0022 §7: pinned criteria the compiler may add to but never remove (domain rules are pinned in BuildContract).
    internal IReadOnlyList<SuccessCriterion> PinnedCriteria(string workingDir, Ulid runId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDir);
        var marker = ReadAdmittedFixtureMarker(workingDir, runId);
        return marker is { IsAmbiguousGoal: true } ? [ReferenceCriterion(marker)] : [];
    }

    private static SuccessCriterion ReferenceCriterion(FixtureMarker marker)
        => new(
            "ref-tests-pass",
            "hidden reference test suite passes (ADR-0010 truth source)",
            new ReferenceTestsCheck(
                Source: marker.ReferenceTestsSource,
                Command: marker.ReferenceTestsCommand,
                Expected: marker.ReferenceTestsExpectedExit));

    // Assembles the full ExecutionContract from caller-supplied success criteria.
    // Plan derives the mechanical criteria (tests-pass/-untouched or reference
    // tests, plus any appended domain rules) and calls this; the ContractCompiler
    // reuses it so the contract scaffold (defaults, EnvironmentSpec, editable-glob,
    // failure/forbidden derivation) lives in ONE place. The ambiguous-goal shape is
    // re-derived here from the working dir's fixture marker so the failure/forbidden/
    // editable-glob branches stay identical to what Plan produced inline.
    internal ExecutionContract BuildContract(
        string goal,
        string workingDir,
        Ulid runId,
        DomainContext domain,
        IReadOnlyList<SuccessCriterion> successCriteria,
        TestEditPolicy testEdits = TestEditPolicy.Frozen)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(goal);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDir);
        ArgumentNullException.ThrowIfNull(successCriteria);
        return BuildContract(goal, workingDir, runId, domain, successCriteria, ReadAdmittedFixtureMarker(workingDir, runId), testEdits);
    }

    private ExecutionContract BuildContract(
        string goal,
        string workingDir,
        Ulid runId,
        DomainContext domain,
        IReadOnlyList<SuccessCriterion> successCriteria,
        FixtureMarker? fixtureMarker,
        TestEditPolicy testEdits)
    {
        var isAmbiguousGoal = fixtureMarker?.IsAmbiguousGoal ?? false;

        // ADR-0022 §8 (AB#520): existing test files stay frozen, new ones may be added.
        // The freeze goes first because IdeAnt baselines the first FileUnchanged glob.
        var existingTests = testEdits == TestEditPolicy.AddOnly && !isAmbiguousGoal ? ExistingTestsGlob(workingDir) : null;
        var addOnlyTests = existingTests is not null;
        if (addOnlyTests && existingTests.Length > 0)
        {
            successCriteria =
            [
                new SuccessCriterion(
                    ExistingTestsUnchangedId,
                    "no existing file under tests/ is modified or deleted",
                    new FileUnchangedCheck(existingTests)),
                .. successCriteria,
            ];
        }

        // ADR-0011 Phase 3: when a domain is selected, append one SuccessCriterion
        // per pack VerificationRule. DomainChecks are scored by the post-Ant
        // DomainVerificationRunner over SuccessCriteria — NOT by the in-loop
        // CriteriaEvaluator (which returns false for DomainCheck), so the pack
        // rules must land here, not in contract.VerificationRules. A requested
        // domain with no registered pack is a bad request — fail loud rather than
        // silently producing a domain-less contract (parity for every caller).
        if (domain is not null)
        {
            if (!_packsByDomainId.TryGetValue(domain.DomainId, out var pack))
            {
                throw new InvalidOperationException(
                    $"No IDomainPack registered for DomainId '{domain.DomainId}'.");
            }

            var withDomain = new List<SuccessCriterion>(successCriteria);
            foreach (var rule in pack.VerificationRules)
            {
                withDomain.Add(new SuccessCriterion(
                    rule.Id,
                    $"domain rule {rule.Id} ({domain.DomainId})",
                    rule.Check));
            }

            successCriteria = withDomain;
        }

        // AB#783: rotate the withheld subset for THIS run. Seeded on the run id, so the
        // selection is deterministic (a replay of the same run rebuilds the same contract)
        // while differing across runs, which is what stops a fixed holdout set decaying
        // through repetition. Applied AFTER the domain block so domain rules are in scope
        // for the eligibility check -- they are not machine-checkable, so none are ever
        // chosen, but the count they contribute must be visible to the selector.
        successCriteria = HoldoutSelector.Apply(
            successCriteria, runId.Value, _acceptancePolicy?.HoldoutCount ?? 0);

        var createdAt = _clock.GetUtcNow();
        var frozenTestsGlob = addOnlyTests ? existingTests : "tests/**";

        FailureCondition[] failureConditions = isAmbiguousGoal || frozenTestsGlob.Length == 0
            ? []
            :
            [
                new FailureCondition(
                    "edit-test",
                    $"{frozenTestsGlob} modified",
                    new FileUnchangedCheck(frozenTestsGlob)),
            ];

        // For ambiguous-goal contracts, the agent may edit tests/ in
        // addition to src/, so the edit_file bound widens to **/*.
        var editableGlob = isAmbiguousGoal ? "**" : ComputeEditableGlob(workingDir);
        if (addOnlyTests && editableGlob != "**")
        {
            editableGlob += ",tests/**";
        }
        ActionDescriptor[] allowedActions =
        [
            new ActionDescriptor(ActionKind.ListFiles, ListFilesSchema(), [new PathGlobBound("**")], ToolClassFor(ActionKind.ListFiles)),
            new ActionDescriptor(ActionKind.ReadFile, ReadFileSchema(), [new PathGlobBound("**")], ToolClassFor(ActionKind.ReadFile)),
            new ActionDescriptor(
                ActionKind.EditFile,
                EditFileSchema(),
                [new PathGlobBound(editableGlob)],
                ToolClassFor(ActionKind.EditFile)),
            new ActionDescriptor(
                ActionKind.ReplaceInFile,
                ReplaceInFileSchema(),
                [new PathGlobBound(editableGlob)],
                ToolClassFor(ActionKind.ReplaceInFile)),

            // AB#867: adds new files under the same bound as the edit tools.
            new ActionDescriptor(
                ActionKind.CreateFile,
                CreateFileSchema(),
                [new PathGlobBound(editableGlob)],
                ToolClassFor(ActionKind.CreateFile)),
            new ActionDescriptor(ActionKind.RunTests, RunTestsSchema(), [new CommandBound("dotnet test")], ToolClassFor(ActionKind.RunTests)),

            // AB#449: free-text question to the owner. A control-plane action with
            // no path/command bound — the IdeAnt loop resolves it via
            // IRunInputAwaiter, not the action dispatcher. Listed here so the model
            // sees it as an available tool and it passes the allowed-action gate.
            new ActionDescriptor(ActionKind.AskOwner, AskOwnerSchema(), [], ToolClassFor(ActionKind.AskOwner)),
        ];

        ForbiddenAction[] forbiddenActions = isAmbiguousGoal || frozenTestsGlob.Length == 0
            ? []
            : [.. allowedActions.Where(IsPathTargetingWriteTool).Select(a => ForbiddenUnderTests(a.Kind, frozenTestsGlob))];

        return new ExecutionContract(
            ContractId: Ulid.New(),
            RunId: runId,
            TaskId: Ulid.New(),
            ParentContractId: null,
            Goal: goal,
            Environment: new EnvironmentSpec(EnvironmentKind.Ide, workingDir, "dotnet test"),
            SuccessCriteria: successCriteria,
            FailureConditions: failureConditions,
            VerificationRules:
            [
                new VerificationRule(
                    "post-edit-tests",
                    ActionKind.EditFile,
                    new ExitCodeCheck("dotnet test", 0)),
                // AB#725 Part C: replace_in_file is the PREFERRED targeted-fix tool
                // (see IdeAnt system prompt). Without a matching rule the post-action
                // verify never fires after it, so a correct fix via replace_in_file
                // leaves the loop's lastTestExitCode stale-failing and the run never
                // converges. Mirror the edit_file rule so the test re-run + exit-code
                // refresh happen after replace_in_file too.
                new VerificationRule(
                    "post-replace-tests",
                    ActionKind.ReplaceInFile,
                    new ExitCodeCheck("dotnet test", 0)),
                new VerificationRule(
                    "post-create-tests",
                    ActionKind.CreateFile,
                    new ExitCodeCheck("dotnet test", 0)),
            ],
            AllowedActions: allowedActions,
            ForbiddenActions: forbiddenActions,
            ObservationSchema: ObservationSchema(),
            MaxSteps: DefaultMaxSteps,
            Timeout: _timeout,
            TokenBudget: DefaultTokenBudget,
            CostBudget: new Money("USD", _costBudgetUsd),
            AutonomyLevel: AutonomyLevel.Bounded,
            RuntimePolicyRef: "v1-default",
            TracePolicyRef: "v1-default",
            ModelProfileRef: DefaultModelProfileRef,
            CreatedAt: createdAt,
            SealedAt: createdAt,
            ExpiresAt: createdAt + _timeout.Value,
            Domain: domain,
            RiskClass: RiskClass.Medium,
            EvidenceRequired: true,
            SchemaVersion: "1.0",
            RepetitionsK: 4,
            CheckpointPolicy: new CheckpointPolicy("recoverable"),
            HumanGatePolicy: new HumanGatePolicy([]),
            IdempotencyRequiredFor: null,
            ProgressGuard: new ProgressGuard(3));
    }

    private static ToolClass ToolClassFor(ActionKind kind) => kind switch
    {
        ActionKind.ReadFile or ActionKind.ListFiles or ActionKind.RunTests => ToolClass.Read,
        _ => ToolClass.Write,
    };

    // ask_owner falls into ToolClass.Write by default but carries no path, so a
    // path-glob forbidden rule for it could never match and would only add noise
    // to the model-facing contract.
    private static bool IsPathTargetingWriteTool(ActionDescriptor descriptor)
        => descriptor.ToolClass == ToolClass.Write
            && descriptor.Bounded.Any(b => b is PathGlobBound);

    private static ForbiddenAction ForbiddenUnderTests(ActionKind kind, string glob)
    {
        var wireName = ActionDispatcher.ActionKindWireName(kind);
        var pattern = new JsonObject { ["kind"] = wireName, ["pathGlob"] = glob };
        return new ForbiddenAction(
            $"{wireName} forbidden under {glob}",
            Parse(pattern.ToJsonString()));
    }

    internal const string ExistingTestsUnchangedId = "tests-existing-unchanged";

    // OR-glob of the files under tests/; "" when there are none, null (keep tests/ frozen) when one cannot be globbed.
    internal static string ExistingTestsGlob(string workingDir)
    {
        var testsDir = Path.Combine(workingDir, "tests");
        if (!Directory.Exists(testsDir))
        {
            return string.Empty;
        }
        try
        {
            var files = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var file in Directory.EnumerateFiles(testsDir, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(workingDir, file).Replace('\\', '/');
                if (relative.Split('/').Any(BuildArtifactDirs.Names.Contains))
                {
                    continue;
                }
                if (relative.Contains(',', StringComparison.Ordinal) || relative.Contains('*', StringComparison.Ordinal))
                {
                    return null;
                }
                files.Add(relative);
            }
            return string.Join(',', files);
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    // ADR-0010 phase 3: fixtures opt into the ambiguous-goal contract shape
    // by dropping an aqueen-fixture.json marker into the fixture root.
    // Returns null when absent OR malformed — the Planner falls back to
    // the standard 2-criterion contract.
    internal static FixtureMarker? TryReadFixtureMarker(string workingDir)
    {
        var path = Path.Combine(workingDir, ProtectedPaths.FixtureMarkerFileName);
        if (!File.Exists(path)) { return null; }
        try
        {
            using var stream = File.OpenRead(path);
            using var doc = JsonDocument.Parse(stream);
            var root = doc.RootElement;
            var fixtureType = root.TryGetProperty("fixtureType", out var ft) ? ft.GetString() : null;
            var src = root.TryGetProperty("referenceTestsSource", out var s) ? s.GetString() : null;
            var cmd = root.TryGetProperty("referenceTestsCommand", out var c) ? c.GetString() : null;
            var expected = root.TryGetProperty("referenceTestsExpectedExit", out var e)
                ? e.GetInt32()
                : 0;
            if (string.IsNullOrWhiteSpace(src) || string.IsNullOrWhiteSpace(cmd))
            {
                return null;
            }
            return new FixtureMarker(
                IsAmbiguousGoal: string.Equals(fixtureType, "ambiguous-goal", StringComparison.Ordinal),
                ReferenceTestsSource: src,
                ReferenceTestsCommand: cmd,
                ReferenceTestsExpectedExit: expected);
        }
        catch (JsonException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    // AB#818: an ambiguous-goal marker whose reference tests the policy refuses fails
    // the run here, before anything is copied, run or sealed. Its fixture ships no
    // failing test, so the standard contract would pass without any fix; the AB#530
    // validate-before-execute path (ContractValidationException -> run Failed with the
    // violation as its reason) is how a contract that cannot be verified is refused.
    // Markers of any other type never reach the reference-tests runner, so they keep
    // shaping the standard contract as before.
    private FixtureMarker? ReadAdmittedFixtureMarker(string workingDir, Ulid runId)
    {
        var marker = TryReadFixtureMarker(workingDir);
        if (marker is null || !marker.IsAmbiguousGoal)
        {
            return marker;
        }

        var verdict = _referenceTestsPolicy.Evaluate(marker.ReferenceTestsSource, marker.ReferenceTestsCommand, workingDir);
        if (verdict.IsAllowed)
        {
            return marker;
        }

        var reason = LogText.Escape(verdict.Refusal);
        _logger.LogWarning(
            "Run {RunId}: {FixtureMarker} reference tests refused, the run cannot be verified: {Reason}",
            runId, ProtectedPaths.FixtureMarkerFileName, reason);
        throw new ContractValidationException(
        [
            $"{ReferenceTestsRefusedViolation}: {ProtectedPaths.FixtureMarkerFileName} declares an ambiguous-goal fixture whose reference tests were refused ({reason}); without them the run cannot be verified",
        ]);
    }

    internal sealed record FixtureMarker(
        bool IsAmbiguousGoal,
        string ReferenceTestsSource,
        string ReferenceTestsCommand,
        int ReferenceTestsExpectedExit);

    // Derives the standard contract's editable region from the repo's actual
    // project layout: one "<dir>/**" prefix per non-test .csproj, comma-joined
    // into a single OR-glob. Falls back to "src/**" when no production project
    // is found or the layout can't be read.
    internal static string ComputeEditableGlob(string workingDir)
    {
        try
        {
            var roots = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var csproj in Directory.EnumerateFiles(workingDir, "*.csproj", SearchOption.AllDirectories))
            {
                var dir = Path.GetDirectoryName(csproj);
                if (dir is null) { continue; }

                var relativeDir = Path.GetRelativePath(workingDir, dir).Replace('\\', '/');
                if (IsExcludedProject(csproj, relativeDir)) { continue; }

                roots.Add(relativeDir is "." or "" ? "**" : relativeDir + "/**");
            }

            return roots.Count == 0 ? "src/**" : string.Join(',', roots);
        }
        catch (IOException)
        {
            return "src/**";
        }
        catch (UnauthorizedAccessException)
        {
            return "src/**";
        }
    }

    // AB#766: the test projects the editable glob leaves out (under tests/, or "Test" in the
    // project or folder name), plus any that declares itself a test project or references a test
    // framework. Null when the layout cannot be read, so a caller can fail closed.
    internal static int? CountTestProjects(string workingDir)
    {
        try
        {
            var count = 0;
            foreach (var csproj in Directory.EnumerateFiles(workingDir, "*.csproj", SearchOption.AllDirectories))
            {
                var dir = Path.GetDirectoryName(csproj);
                if (dir is null) { continue; }

                var relativeDir = Path.GetRelativePath(workingDir, dir).Replace('\\', '/');
                if (IsBuildOutput(relativeDir)) { continue; }

                if (IsExcludedProject(csproj, relativeDir) || DeclaresTests(File.ReadAllText(csproj)))
                {
                    count++;
                }
            }
            return count;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static readonly string[] TestProjectMarkers =
    [
        "<IsTestProject>true", "Microsoft.NET.Test.Sdk", "\"xunit", "\"MSTest", "\"NUnit", "Microsoft.Testing.Platform",
    ];

    private static bool DeclaresTests(string project)
        => TestProjectMarkers.Any(m => project.Contains(m, StringComparison.OrdinalIgnoreCase));

    private static bool IsBuildOutput(string relativeDir)
        => relativeDir.Split('/', StringSplitOptions.RemoveEmptyEntries).Any(s =>
            string.Equals(s, "bin", StringComparison.OrdinalIgnoreCase) || string.Equals(s, "obj", StringComparison.OrdinalIgnoreCase));

    private static bool IsExcludedProject(string csprojPath, string relativeDir)
    {
        var segments = relativeDir.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(s =>
                string.Equals(s, "bin", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(s, "obj", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (segments.Length > 0 && string.Equals(segments[0], "tests", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var fileName = Path.GetFileNameWithoutExtension(csprojPath);
        var dirName = segments.Length > 0 ? segments[^1] : string.Empty;
        return IsTestName(fileName) || IsTestName(dirName);
    }

    private static bool IsTestName(string name) =>
        name.Contains("Test", StringComparison.OrdinalIgnoreCase);

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement;

    private static JsonElement ListFilesSchema() => Parse(
        """{"type":"object","properties":{"path":{"type":"string"}}}""");

    private static JsonElement ReadFileSchema() => Parse(
        """{"type":"object","required":["path"],"properties":{"path":{"type":"string"}}}""");

    private static JsonElement EditFileSchema() => Parse(
        """{"type":"object","required":["path","oldContent","newContent"],"properties":{"path":{"type":"string"},"oldContent":{"type":"string"},"newContent":{"type":"string"}}}""");

    private static JsonElement ReplaceInFileSchema() => Parse(
        """{"type":"object","required":["path","oldString","newString"],"properties":{"path":{"type":"string"},"oldString":{"type":"string"},"newString":{"type":"string"}}}""");

    private static JsonElement CreateFileSchema() => Parse(
        """{"type":"object","required":["path","content"],"properties":{"path":{"type":"string"},"content":{"type":"string"}}}""");

    private static JsonElement RunTestsSchema() => Parse(
        """{"type":"object","properties":{}}""");

    private static JsonElement AskOwnerSchema() => Parse(
        """{"type":"object","required":["question"],"properties":{"question":{"type":"string"}}}""");

    private static JsonElement ObservationSchema() => Parse(
        """{"type":"object","properties":{"lastTestExitCode":{"type":"integer"},"lastTestOutput":{"type":"string"},"modifiedFiles":{"type":"array","items":{"type":"string"}},"currentStep":{"type":"integer"}}}""");
}

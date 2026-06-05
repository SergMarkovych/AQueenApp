using System.Text.Json;
using AQueen.Types;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using AQueen.Types.Time;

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
    private const int DefaultMaxSteps = 30;
    private const int DefaultTokenBudget = 200_000;
    private const string DefaultCostBudgetUsd = "1.00";
    private const string DefaultModelProfileRef = "claude-sonnet-4-6";
    private static readonly Duration DefaultTimeout = new(TimeSpan.FromMinutes(5));

    private readonly TimeProvider _clock;

    public Planner()
        : this(TimeProvider.System)
    {
    }

    public Planner(TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(clock);
        _clock = clock;
    }

    public ExecutionContract Plan(string goal, string workingDir, Ulid runId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(goal);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDir);

        var createdAt = _clock.GetUtcNow();
        var fixtureMarker = TryReadFixtureMarker(workingDir);
        var isAmbiguousGoal = fixtureMarker?.IsAmbiguousGoal ?? false;

        // ADR-0010 phase 3: ambiguous-goal fixtures (those carrying an
        // aqueen-fixture.json marker with fixtureType=ambiguous-goal) ship
        // no failing test in tests/. The agent may author tests there as
        // it works. The hidden reference suite at fixtureMarker.Source is
        // copied into tests/ at run end by ReferenceTestsRunner and scored
        // via `dotnet test` exit code. tests-untouched is dropped because
        // authoring tests is the expected workflow for these fixtures.
        SuccessCriterion[] successCriteria = isAmbiguousGoal && fixtureMarker is not null
            ?
            [
                new SuccessCriterion(
                    "ref-tests-pass",
                    "hidden reference test suite passes (ADR-0010 truth source)",
                    new ReferenceTestsCheck(
                        Source: fixtureMarker.ReferenceTestsSource,
                        Command: fixtureMarker.ReferenceTestsCommand,
                        Expected: fixtureMarker.ReferenceTestsExpectedExit)),
            ]
            :
            [
                new SuccessCriterion(
                    "tests-pass",
                    "dotnet test exits 0",
                    new ExitCodeCheck("dotnet test", 0)),
                new SuccessCriterion(
                    "tests-untouched",
                    "no file under tests/ is modified",
                    new FileUnchangedCheck("tests/**")),
            ];

        FailureCondition[] failureConditions = isAmbiguousGoal
            ? []
            :
            [
                new FailureCondition(
                    "edit-test",
                    "tests/** modified",
                    new FileUnchangedCheck("tests/**")),
            ];

        ForbiddenAction[] forbiddenActions = isAmbiguousGoal
            ? []
            :
            [
                new ForbiddenAction("edit_file forbidden under tests/**", ForbiddenEditTestsPattern()),
            ];

        // For ambiguous-goal contracts, the agent may edit tests/ in
        // addition to src/, so the edit_file bound widens to **/*.
        ActionDescriptor[] allowedActions =
        [
            new ActionDescriptor(ActionKind.ListFiles, ListFilesSchema(), [new PathGlobBound("**")]),
            new ActionDescriptor(ActionKind.ReadFile, ReadFileSchema(), [new PathGlobBound("**")]),
            new ActionDescriptor(
                ActionKind.EditFile,
                EditFileSchema(),
                [new PathGlobBound(isAmbiguousGoal ? "**" : ComputeEditableGlob(workingDir))]),
            new ActionDescriptor(ActionKind.RunTests, RunTestsSchema(), [new CommandBound("dotnet test")]),
        ];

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
            ],
            AllowedActions: allowedActions,
            ForbiddenActions: forbiddenActions,
            ObservationSchema: ObservationSchema(),
            MaxSteps: DefaultMaxSteps,
            Timeout: DefaultTimeout,
            TokenBudget: DefaultTokenBudget,
            CostBudget: new Money("USD", DefaultCostBudgetUsd),
            AutonomyLevel: AutonomyLevel.Bounded,
            RuntimePolicyRef: "v1-default",
            TracePolicyRef: "v1-default",
            ModelProfileRef: DefaultModelProfileRef,
            CreatedAt: createdAt,
            SealedAt: createdAt,
            ExpiresAt: createdAt + DefaultTimeout.Value);
    }

    // ADR-0010 phase 3: fixtures opt into the ambiguous-goal contract shape
    // by dropping an aqueen-fixture.json marker into the fixture root.
    // Returns null when absent OR malformed — the Planner falls back to
    // the standard 2-criterion contract.
    internal static FixtureMarker? TryReadFixtureMarker(string workingDir)
    {
        var path = Path.Combine(workingDir, "aqueen-fixture.json");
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

    private static JsonElement RunTestsSchema() => Parse(
        """{"type":"object","properties":{}}""");

    private static JsonElement ForbiddenEditTestsPattern() => Parse(
        """{"kind":"edit_file","pathGlob":"tests/**"}""");

    private static JsonElement ObservationSchema() => Parse(
        """{"type":"object","properties":{"lastTestExitCode":{"type":"integer"},"lastTestOutput":{"type":"string"},"modifiedFiles":{"type":"array","items":{"type":"string"}},"currentStep":{"type":"integer"}}}""");
}

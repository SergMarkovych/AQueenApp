using System.Diagnostics;
using System.Text.Json;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Ledger;
using AQueen.App.Engine.Exceptions;
using AQueen.App.Engine.Ants.Ide;

namespace AQueen.App.Engine.Runtime;

// Action Sandbox boundary. The four ordered checks in docs/03-runtime-security.md
// §10.1 run before any handler is invoked. Failure of any check throws
// ContractViolationException with a Rule tag the runtime loop logs into the
// failure ledger entry.
public sealed class ActionDispatcher : IActionDispatcher
{
    private readonly Dictionary<ActionKind, IActionHandler> _handlers;

    // ADR-0025 AD-1: null judges add-only contracts as if no run may add tests (fail closed).
    private readonly ITestEditPolicy _testEdits;

    public ActionDispatcher(IEnumerable<IActionHandler> handlers)
        : this(handlers, null)
    {
    }

    public ActionDispatcher(IEnumerable<IActionHandler> handlers, ITestEditPolicy testEdits)
    {
        ArgumentNullException.ThrowIfNull(handlers);
        _testEdits = testEdits;
        var byKind = new Dictionary<ActionKind, IActionHandler>();
        foreach (var h in handlers)
        {
            if (!byKind.TryAdd(h.Kind, h))
            {
                throw new ArgumentException($"Duplicate handler for ActionKind {h.Kind}.", nameof(handlers));
            }
        }
        _handlers = byKind;
    }

    public Task<ActionResult> DispatchAsync(
        AgentAction action,
        ExecutionContract contract,
        CancellationToken ct)
        => DispatchAsync(action, contract, null, ct);

    public async Task<ActionResult> DispatchAsync(
        AgentAction action,
        ExecutionContract contract,
        TestEditSnapshot testEdits,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(contract);
        ct.ThrowIfCancellationRequested();

        // 1. Allowed-action gate.
        var descriptor = contract.AllowedActions.FirstOrDefault(a => a.Kind == action.Kind)
            ?? throw new ContractViolationException(
                "allowed-action",
                $"action.kind '{action.Kind}' is not in contract.allowedActions.");

        // 2. Input schema validation.
        if (!SchemaValidator.TryValidate(action.Input, descriptor.Schema, out var schemaError))
        {
            throw new ContractViolationException(
                "input-schema",
                $"action.kind '{action.Kind}' input does not match schema: {schemaError}");
        }

        // 3. Bound enforcement (path globs and command allowlists).
        foreach (var bound in descriptor.Bounded)
        {
            EnforceBound(action, bound, contract);
        }

        // 3b. Protected-path gate (AB#818): holds even when the bound is "**". AB#867:
        // create_file may not add a project file either (ADR-0025 D2).
        if (descriptor.ToolClass == ToolClass.Write
            && action.Input.TryGetProperty("path", out var writePathEl)
            && writePathEl.ValueKind == JsonValueKind.String
            && (ProtectedPaths.IsProtected(contract.Environment.WorkingDir, writePathEl.GetString())
                || (action.Kind == ActionKind.CreateFile && ProtectedPaths.IsProjectFile(writePathEl.GetString()))))
        {
            throw new ContractViolationException(
                "protected-path",
                $"action input 'path' '{writePathEl.GetString()}' is a protected file and cannot be modified.");
        }

        // 3c. Test-edit gate (ADR-0025 AD-1): under an add-only contract a new test file may be
        // written, a test file that existed at run start and build configuration may not.
        if (descriptor.ToolClass == ToolClass.Write
            && action.Input.TryGetProperty("path", out var testPathEl)
            && testPathEl.ValueKind == JsonValueKind.String)
        {
            EnforceTestEdits(contract, testEdits, testPathEl.GetString());
            await EnforceNoTestHookAsync(action, contract, testEdits, testPathEl.GetString(), ct).ConfigureAwait(false);
        }

        // 4. Forbidden-action gate.
        var refactorFreeze = CriteriaEvaluator.RefactorFreezeGlobOf(contract);
        foreach (var forbidden in contract.ForbiddenActions)
        {
            if (MatchesForbidden(action, forbidden, refactorFreeze))
            {
                throw new ContractViolationException(
                    "forbidden-action",
                    $"action matches forbidden pattern: {forbidden.Rule}.");
            }
        }

        if (!_handlers.TryGetValue(action.Kind, out var handler))
        {
            throw new InvalidOperationException(
                $"No handler registered for ActionKind {action.Kind} (contract allowed it but Host has no handler).");
        }

        var stopwatch = Stopwatch.StartNew();
        var result = await handler.ExecuteAsync(action.Input, contract, ct).ConfigureAwait(false);
        stopwatch.Stop();

        return new ActionResult(
            Status:     result.Ok ? ActionResultStatus.Ok : ActionResultStatus.Error,
            Output:     result.Output,
            Error:      result.Error,
            DurationMs: (int)stopwatch.ElapsedMilliseconds);
    }

    private void EnforceTestEdits(ExecutionContract contract, TestEditSnapshot testEdits, string path)
    {
        var verdict = _testEdits?.Classify(contract, testEdits, path)
            ?? TestEditRules.Classify(contract, testEdits, path, addOnlyAllowed: false);
        switch (verdict)
        {
            case TestPathClass.FrozenExistingTest:
                throw new ContractViolationException(
                    "frozen-test",
                    $"'{path}' is a test file that was there when the task started; existing tests cannot be changed, renamed or deleted. Add a new test file instead.");
            case TestPathClass.FrozenBuildConfig:
                throw new ContractViolationException(
                    "frozen-build-config",
                    $"'{path}' is build configuration (a project, solution, props or targets file, test settings, or analyzer or style settings), which cannot be added or changed in this task.");
        }
    }

    // AB#874: under an add-only contract a write may not add a test-framework hook to a C# file
    // outside the test roots: in a single-project repo it would run before the old tests.
    // AB#889: and may not create or change an F# or Visual Basic source.
    private async Task EnforceNoTestHookAsync(AgentAction action, ExecutionContract contract, TestEditSnapshot testEdits, string path, CancellationToken ct)
    {
        if (TestEditRules.NonCSharpSourceViolation(contract, path) is { } nonCSharp)
        {
            throw new ContractViolationException("non-csharp-source", nonCSharp + ".");
        }
        if (TestEditRules.RootsOf(contract) is null || !TestEditRules.IsCSharpWrite(contract, path))
        {
            return;
        }

        var content = await ContentAfterAsync(action, contract.Environment.WorkingDir, path, ct).ConfigureAwait(false);

        // AB#891: no #line / #pragma checksum directive the file did not have at run start.
        if (TestEditRules.SourceMapViolation(contract, testEdits, path, content) is { } sourceMap)
        {
            throw new ContractViolationException("source-map", sourceMap + ".");
        }

        var violation = _testEdits is null
            ? TestEditRules.TestHookViolation(contract, testEdits, path, content)
            : _testEdits.TestHookViolation(contract, testEdits, path, content);
        if (violation is not null)
        {
            throw new ContractViolationException("test-hook", violation + ".");
        }
    }

    // The file's content after the write, null when the write would fail anyway (the handler
    // reports why).
    private static async Task<string> ContentAfterAsync(AgentAction action, string workingDir, string path, CancellationToken ct)
    {
        switch (action.Kind)
        {
            case ActionKind.CreateFile:
                return action.Input.GetProperty("content").GetString();
            case ActionKind.EditFile:
                return action.Input.GetProperty("newContent").GetString();
            case ActionKind.ReplaceInFile:
                if (!FileEditing.TryEnsureContained(workingDir, path, out var fullPath, out _) || !File.Exists(fullPath))
                {
                    return null;
                }
                var current = await File.ReadAllTextAsync(fullPath, ct).ConfigureAwait(false);
                return FileEditing.ReplaceExactlyOnce(current, action.Input.GetProperty("oldString").GetString(), action.Input.GetProperty("newString").GetString()).Content;
            default:
                return null;
        }
    }

    private static void EnforceBound(AgentAction action, BoundSpec bound, ExecutionContract contract)
    {
        switch (bound)
        {
            case PathGlobBound glob:
                {
                    // Path bound only applies to actions that carry a "path" input field.
                    if (!action.Input.TryGetProperty("path", out var pathEl) || pathEl.ValueKind != JsonValueKind.String)
                    {
                        return;
                    }
                    var path = pathEl.GetString();
                    if (string.IsNullOrEmpty(path))
                    {
                        throw new ContractViolationException("bound-path", "action input 'path' is empty.");
                    }
                    // Reject only an actual ".." path SEGMENT (traversal), not the
                    // two characters anywhere — otherwise a legitimate filename like
                    // "src/lib..v2.cs" is wrongly blocked. Normalize separators first.
                    var normForTraversal = path.Replace('\\', '/');
                    if (normForTraversal == ".."
                        || normForTraversal.StartsWith("../", StringComparison.Ordinal)
                        || normForTraversal.EndsWith("/..", StringComparison.Ordinal)
                        || normForTraversal.Contains("/../", StringComparison.Ordinal))
                    {
                        throw new ContractViolationException(
                            "bound-path-traversal",
                            $"action input 'path' contains '..' traversal: '{path}'.");
                    }
                    if (Path.IsPathRooted(path))
                    {
                        throw new ContractViolationException(
                            "bound-path-rooted",
                            $"action input 'path' must be relative to workingDir: '{path}'.");
                    }
                    if (!GlobMatcher.Matches(path, glob.Pattern))
                    {
                        throw new ContractViolationException(
                            "bound-path-glob",
                            $"action input 'path' '{path}' does not match glob '{glob.Pattern}'.");
                    }
                    break;
                }
            case CommandBound cmd:
                {
                    // Command bound: input may carry an explicit "command", or the bound itself
                    // IS the command (e.g. run_tests at v1). When input doesn't carry one,
                    // the bound is informational — the handler is responsible for using exactly
                    // bound.Command and not concatenating extra arguments.
                    if (action.Input.TryGetProperty("command", out var cmdEl)
                        && cmdEl.ValueKind == JsonValueKind.String
                        && !string.Equals(cmdEl.GetString(), cmd.Command, StringComparison.Ordinal))
                    {
                        throw new ContractViolationException(
                            "bound-command",
                            $"action input 'command' must equal '{cmd.Command}'; got '{cmdEl.GetString()}'.");
                    }
                    break;
                }
            default:
                throw new InvalidOperationException($"Unknown BoundSpec: {bound.GetType().Name}.");
        }
    }

    internal static bool MatchesForbidden(AgentAction action, ForbiddenAction forbidden) => MatchesForbidden(action, forbidden, refactorFreezeGlob: null);

    // AB#913: refactorFreezeGlob, the contract's "Clean up code" freeze: only a pathGlob equal to it
    // matches "**/<name>" parts.
    internal static bool MatchesForbidden(AgentAction action, ForbiddenAction forbidden, string refactorFreezeGlob)
    {
        // ForbiddenAction.pattern is a JsonElement matcher. v1 only encodes
        // { "kind": "<action-kind>", "pathGlob": "<glob>" } shape.
        if (forbidden.Pattern.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (forbidden.Pattern.TryGetProperty("kind", out var kindEl)
            && kindEl.ValueKind == JsonValueKind.String
            && !string.Equals(kindEl.GetString(), ActionKindWireName(action.Kind), StringComparison.Ordinal))
        {
            return false;
        }

        if (forbidden.Pattern.TryGetProperty("pathGlob", out var globEl)
            && globEl.ValueKind == JsonValueKind.String
            && action.Input.TryGetProperty("path", out var pathEl)
            && pathEl.ValueKind == JsonValueKind.String)
        {
            var glob = globEl.GetString()!;
            return GlobMatcher.Matches(pathEl.GetString()!, glob, CriteriaEvaluator.IsRefactorFreeze(refactorFreezeGlob, glob));
        }

        // No discriminator we know — be conservative and don't claim a match.
        return false;
    }

    internal static string ActionKindWireName(ActionKind kind) => kind switch
    {
        ActionKind.ListFiles      => "list_files",
        ActionKind.ReadFile       => "read_file",
        ActionKind.EditFile       => "edit_file",
        ActionKind.ReplaceInFile  => "replace_in_file",
        ActionKind.RunTests       => "run_tests",
        ActionKind.AskOwner       => "ask_owner",
        ActionKind.CreateFile     => "create_file",
        _                    => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };
}

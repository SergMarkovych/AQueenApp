using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using AQueen.App.Business.Run;
using AQueen.App.Engine.Runtime;
using AQueen.Types;
using AQueen.Types.Configurations;
using AQueen.Types.Gateway;
using AQueen.Types.Ids;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AQueen.App.Engine.ModelGateway;

// Runs the claude CLI as a full autonomous agent against a sandbox directory.
//
// Invocation: claude -p --output-format json --dangerously-skip-permissions
//             --max-turns <N>   (prompt on stdin, WorkingDirectory = sandboxDir)
//
// CONTAINMENT (load-bearing, security): the PRIMARY containment is cwd + the absence
// of --add-dir — with the process WorkingDirectory set to the sandbox and no extra
// directory grant, claude's file tools (Read/Edit/Write) are scoped to that directory.
// The escape check below is the BACKSTOP: a hash snapshot of configured PROTECTED
// paths is taken before and after; if any protected path changed, EscapeDetected is
// set and the delegation is treated as FAILED (its result is not trusted). The
// residual risk this does NOT close is Bash: --dangerously-skip-permissions lets the
// agent run arbitrary shell commands, which can read or write anywhere the OS user
// can. That residual is accepted per owner sign-off for controlled-repo experiments
// only (AB#545), and the protected-path backstop at least flags an out-of-sandbox
// write after the fact. Inside the sandbox, the before/after diff is also checked
// against ProtectedPaths (e.g. aqueen-fixture.json): any such change sets EscapeDetected
// and fails the run, and the protected files are restored to their pre-run bytes.
public sealed class ClaudeCliDelegate : IClaudeCliDelegate
{
    private readonly IClaudeCliProcess _process;
    private readonly ClaudeCliDelegateSettings _settings;
    private readonly string _model;
    private readonly IModelCallAuditor _auditor;
    private readonly TimeProvider _clock;
    private readonly ILogger<ClaudeCliDelegate> _logger;

    public ClaudeCliDelegate(
        IClaudeCliProcess process,
        IOptions<ClaudeCliDelegateSettings> settings,
        IOptions<EscalationSettings> escalation,
        IModelCallAuditor auditor,
        TimeProvider clock,
        ILogger<ClaudeCliDelegate> logger)
        : this(process, settings?.Value!, auditor, escalation?.Value, clock, logger)
    {
    }

    internal ClaudeCliDelegate(
        IClaudeCliProcess process,
        ClaudeCliDelegateSettings settings,
        IModelCallAuditor auditor,
        EscalationSettings? escalation = null,
        TimeProvider? clock = null,
        ILogger<ClaudeCliDelegate>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(process);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(auditor);
        _process = process;
        _settings = settings;
        _model = EffectiveModel(settings, escalation);
        _auditor = auditor;
        _clock = clock ?? TimeProvider.System;
        _logger = logger ?? NullLogger<ClaudeCliDelegate>.Instance;
    }

    // The audit row's ModelId when no model is passed and the CLI runs the subscription
    // default; the same label ClaudeCliSettings.Model defaults to.
    internal const string SubscriptionDefaultModelId = "claude-cli";

    // AB#823: EscalationSettings.DelegateModel, when set, is the model the delegate runs;
    // otherwise its own ClaudeCliDelegateSettings.Model. Empty means the subscription default.
    internal static string EffectiveModel(ClaudeCliDelegateSettings settings, EscalationSettings? escalation)
        => !string.IsNullOrWhiteSpace(escalation?.DelegateModel)
            ? escalation.DelegateModel
            : settings.Model ?? string.Empty;

    private const string ModelErrorStopReason = "model_error";

    private const string EscapeStopReason = "escape_detected";

    private readonly record struct DelegateAudit(
        bool Succeeded,
        string StopReason,
        string? ErrorClass,
        decimal CostUsd,
        int NumTurns,
        string? Response);

    // AB#823: one row per run that reached the CLI, written to the same audit the gateways
    // write. The CLI reports no token counts, so those stay 0; cost and turns are its own.
    // The write ignores the run's token: a cancelled run is the one whose cost would
    // otherwise go missing. A failed write is logged and never changes the run's result,
    // which carries the diff and escape signal the caller acts on.
    private async Task AuditAsync(
        DelegateCallContext call,
        ClaudeCliProcessRequest request,
        DateTimeOffset startedAt,
        DateTimeOffset finishedAt,
        DelegateAudit audit)
    {
        var modelId = string.IsNullOrWhiteSpace(_model) ? SubscriptionDefaultModelId : _model;
        try
        {
            var row = new ModelCallAuditRow(
                CallId: Ulid.New(),
                RunId: call.RunId,
                ContractId: call.ContractId,
                TaskId: call.TaskId,
                StepNumber: call.StepNumber,
                CallerActorId: call.CallerActorId,
                ModelId: modelId,
                Attempt: 1,
                StartedAt: startedAt,
                FinishedAt: finishedAt,
                DurationMs: (int)(finishedAt - startedAt).TotalMilliseconds,
                InputTokens: 0,
                OutputTokens: 0,
                CacheReadTokens: 0,
                CacheCreationTokens: 0,
                Cost: new Money("USD", audit.CostUsd.ToString(UsdFormat, CultureInfo.InvariantCulture)),
                StopReason: audit.StopReason,
                Outcome: audit.Succeeded ? "success" : "failed",
                ErrorClass: audit.ErrorClass,
                RequestHash: HashText(string.Join('\n', request.Arguments) + "\n" + request.StdinPrompt),
                ResponseHash: audit.Response is null ? null : HashText(audit.Response),
                Provider: ModelProviders.ClaudeCli,
                Host: null,
                NumTurns: audit.NumTurns);
            await _auditor.WriteAsync(row, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Model-call audit write failed for claude CLI delegate run {RunId} step {StepNumber}; the delegation's result is unchanged.",
                call.RunId.Value,
                call.StepNumber);
        }
    }

    // Six decimals like every gateway's amounts, never rounded (RunDetailProjection.ToUsd).
    private const string UsdFormat = "0.000000############################";

    private static string HashText(string text)
        => Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));

    public async Task<DelegateResult> RunAsync(string taskPrompt, string sandboxDir, DelegateCallContext call, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(taskPrompt);
        ArgumentNullException.ThrowIfNull(sandboxDir);
        ArgumentNullException.ThrowIfNull(call);
        ct.ThrowIfCancellationRequested();

        var sandboxRoot = Path.GetFullPath(sandboxDir);
        if (!Directory.Exists(sandboxRoot))
        {
            throw new DirectoryNotFoundException($"Sandbox directory does not exist: '{sandboxRoot}'.");
        }

        var beforeSandbox = SnapshotTree(sandboxRoot);
        var protectedOriginals = CaptureProtectedOriginals(sandboxRoot);
        var protectedRoots = ResolveProtectedRoots(sandboxRoot);
        var beforeProtected = SnapshotProtected(protectedRoots, sandboxRoot);

        var request = BuildProcessRequest(taskPrompt, sandboxRoot);
        var startedAt = _clock.GetUtcNow();
        DateTimeOffset? finishedAt = null;
        ClaudeCliProcessResult? completed = null;
        ClaudeCliProcessResult result;
        Dictionary<string, string> afterSandbox;
        Dictionary<string, string> afterProtected;
        try
        {
            result = await _process.RunAsync(request, ct).ConfigureAwait(false);
            completed = result;
            finishedAt = _clock.GetUtcNow();
            afterSandbox = SnapshotTree(sandboxRoot);
            afterProtected = SnapshotProtected(protectedRoots, sandboxRoot);
        }
        catch (Exception ex)
        {
            // A CLI fault or an after-run snapshot that throws (e.g. a subdirectory the agent
            // made unlistable) still puts the protected files back. A clean restore lets the
            // fault leave RunAsync unchanged. A failed one is an escape (AB#852): the run comes
            // back as the failed, escaped result the success path reports, naming the fault,
            // and a cancellation stays a cancellation that carries the failures, so the
            // executor fails the run instead of resuming it in this sandbox.
            // AB#823: every path out of here is audited first, with the fault's type. When the
            // CLI itself finished and only the after-run walk threw, the row keeps the cost,
            // turns and response the CLI reported.
            var faultedAt = finishedAt ?? _clock.GetUtcNow();
            var (spentUsd, spentTurns) = completed is null ? (0m, 0) : SpendOf(completed);
            var faultRestore = RestoreAfterRun(protectedOriginals, beforeSandbox, sandboxRoot);
            if (faultRestore.Failures.Count == 0)
            {
                await AuditAsync(call, request, startedAt, faultedAt, new DelegateAudit(false, ModelErrorStopReason, ex.GetType().Name, spentUsd, spentTurns, completed?.Stdout)).ConfigureAwait(false);
                throw;
            }

            await AuditAsync(call, request, startedAt, faultedAt, new DelegateAudit(false, EscapeStopReason, ex.GetType().Name, spentUsd, spentTurns, completed?.Stdout)).ConfigureAwait(false);
            var reason = EscapeReason([.. faultRestore.Changed.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)], faultRestore.Failures);
            if (ex is OperationCanceledException && ct.IsCancellationRequested)
            {
                throw new DelegateRestoreFailedCanceledException(reason, faultRestore.Failures, ex, ct);
            }

            return new DelegateResult(
                Succeeded: false,
                Diff: [],
                Notes: $"{reason}; claude CLI delegate threw {ex.GetType().Name}: {ex.Message}",
                CostUsd: 0m,
                NumTurns: 0,
                EscapeDetected: true);
        }

        var restore = RestoreAfterRun(protectedOriginals, beforeSandbox, sandboxRoot);
        var diff = DiffTrees(beforeSandbox, afterSandbox);
        var protectedInSandbox = ProtectedSandboxChanges(diff, sandboxRoot)
            .Concat(restore.Changed)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();
        var escapeDetected = ProtectedChanged(beforeProtected, afterProtected)
            || protectedInSandbox.Count > 0
            || restore.Failures.Count > 0;

        var (envelopeOk, notes, costUsd, numTurns, subtype) = ClassifyEnvelope(result);
        if (protectedInSandbox.Count > 0 || restore.Failures.Count > 0)
        {
            var reason = EscapeReason(protectedInSandbox, restore.Failures);
            notes = notes is null ? reason : reason + "; " + notes;
        }

        // A protected path changing forces failure regardless of what the CLI reported:
        // the run cannot be trusted once it has touched something outside the sandbox,
        // or a file inside it that ActionDispatcher's protected-path rule denies.
        var succeeded = envelopeOk && !escapeDetected;

        var stopReason = escapeDetected ? EscapeStopReason : subtype ?? ModelErrorStopReason;
        await AuditAsync(call, request, startedAt, finishedAt.Value, new DelegateAudit(succeeded, stopReason, null, costUsd, numTurns, result.Stdout)).ConfigureAwait(false);

        return new DelegateResult(
            Succeeded: succeeded,
            Diff: diff,
            Notes: notes,
            CostUsd: costUsd,
            NumTurns: numTurns,
            EscapeDetected: escapeDetected);
    }

    // No --add-dir: keeps claude's file tools scoped to the WorkingDirectory (the
    // sandbox). --dangerously-skip-permissions lets the agent actually use Edit/Bash
    // without an interactive approval prompt (there is no human at the console).
    internal ClaudeCliProcessRequest BuildProcessRequest(string taskPrompt, string sandboxRoot)
        => BuildProcessRequest(taskPrompt, sandboxRoot, Environment.GetEnvironmentVariables());

    internal ClaudeCliProcessRequest BuildProcessRequest(string taskPrompt, string sandboxRoot, System.Collections.IDictionary sourceEnvironment)
    {
        var args = new List<string>
        {
            "-p",
            "--output-format",
            "json",
            "--dangerously-skip-permissions",
            "--max-turns",
            _settings.MaxTurns.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };
        args.AddRange(ClaudeCliIsolation.Arguments);
        if (!string.IsNullOrWhiteSpace(_model))
        {
            args.Add("--model");
            args.Add(_model);
        }

        return new ClaudeCliProcessRequest(
            ExePath: _settings.ExePath,
            Arguments: args,
            StdinPrompt: taskPrompt,
            WorkingDirectory: sandboxRoot,
            TimeoutSeconds: _settings.TimeoutSeconds,
            Environment: ClaudeCliIsolation.BuildEnvironment(sourceEnvironment));
    }

    // (ok, notes, costUsd, numTurns, subtype). A non-zero exit, an is_error envelope, a
    // subscription/auth cap or a non-JSON envelope all classify as not-ok; the CLI's
    // result text (or the failure detail) is surfaced as Notes. Reuses the runner's
    // subscription-marker heuristic so a usage cap is reported, not mistaken for success.
    internal static (bool Ok, string? Notes, decimal CostUsd, int NumTurns, string? Subtype) ClassifyEnvelope(
        ClaudeCliProcessResult result)
    {
        var stdout = result.Stdout?.Trim() ?? string.Empty;
        var stderr = result.Stderr?.Trim() ?? string.Empty;
        var combined = (stdout + "\n" + stderr).Trim();

        if (ClaudeCliRunner.LooksLikeSubscriptionOrAuthFailure(combined))
        {
            return (false, "claude CLI hit a subscription/usage limit or auth issue: " + Truncate(combined, 400), 0m, 0, null);
        }

        DelegateEnvelope? envelope = null;
        if (stdout.Length > 0)
        {
            try
            {
                envelope = JsonSerializer.Deserialize<DelegateEnvelope>(stdout, CliJson);
            }
            catch (JsonException)
            {
                envelope = null;
            }
        }

        if (envelope is null)
        {
            var detail = stderr.Length > 0 ? stderr : stdout;
            return (false, $"claude CLI delegate failed (exit {result.ExitCode}): " + Truncate(detail, 400), 0m, 0, null);
        }

        var cost = envelope.TotalCostUsd ?? 0m;
        var turns = envelope.NumTurns;
        var ok = result.ExitCode == 0 && !envelope.IsError;
        var notes = string.IsNullOrWhiteSpace(envelope.Result)
            ? (ok ? null : $"claude CLI delegate reported an error (subtype: {envelope.Subtype ?? "unknown"}).")
            : envelope.Result;

        return (ok, notes, cost, turns, string.IsNullOrWhiteSpace(envelope.Subtype) ? null : envelope.Subtype);
    }

    private static (decimal CostUsd, int NumTurns) SpendOf(ClaudeCliProcessResult result)
    {
        var (_, _, costUsd, numTurns, _) = ClassifyEnvelope(result);
        return (costUsd, numTurns);
    }

    // The sandbox's parent is added to the protected set at runtime so a sibling run's
    // directory (and the runs/ root) is also guarded by the backstop.
    private IReadOnlyList<string> ResolveProtectedRoots(string sandboxRoot)
    {
        var roots = new List<string>();
        foreach (var configured in _settings.ProtectedPaths ?? [])
        {
            if (string.IsNullOrWhiteSpace(configured))
            {
                continue;
            }

            // Only ABSOLUTE protected paths are honored. A relative entry resolves
            // against the service's working dir (bin/ at runtime), not the repo, so it
            // would silently guard the wrong location — skip it rather than give a
            // false sense of protection.
            if (!Path.IsPathFullyQualified(configured))
            {
                continue;
            }

            var full = Path.GetFullPath(configured);
            if (Directory.Exists(full) || File.Exists(full))
            {
                roots.Add(full);
            }
        }

        var parent = Directory.GetParent(sandboxRoot)?.FullName;
        if (parent is not null)
        {
            roots.Add(parent);
        }

        // The sandbox itself is the one place changes are expected — never guard it,
        // even if a configured protected path nests it.
        return roots
            .Where(r => !PathEqualsOrContains(sandboxRoot, r) && !IsSameOrUnder(r, sandboxRoot))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static Dictionary<string, string> SnapshotTree(string root)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
            map[rel] = HashFile(file);
        }

        return map;
    }

    // Protected paths are guarded by a flat content-hash over every file under each
    // root. The sandbox subtree is excluded — when a protected root is the sandbox's
    // PARENT, its recursive walk would otherwise re-include the sandbox files and a
    // legitimate sandbox edit would falsely trip the escape check. A change to any
    // remaining file is an escape signal; the map is keyed by absolute path.
    private static Dictionary<string, string> SnapshotProtected(IReadOnlyList<string> roots, string sandboxRoot)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in roots)
        {
            if (File.Exists(root))
            {
                map[root] = HashFile(root);
                continue;
            }

            if (!Directory.Exists(root))
            {
                continue;
            }

            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                if (IsSameOrUnder(file, sandboxRoot))
                {
                    continue;
                }

                map[file] = HashFile(file);
            }
        }

        return map;
    }

    private static bool ProtectedChanged(
        IReadOnlyDictionary<string, string> before,
        IReadOnlyDictionary<string, string> after)
    {
        if (before.Count != after.Count)
        {
            return true;
        }

        foreach (var (path, hash) in before)
        {
            if (!after.TryGetValue(path, out var afterHash) || !string.Equals(hash, afterHash, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    // AB#830: sandbox changes the agent's own write tools would have been denied —
    // the same ProtectedPaths rule ActionDispatcher applies, with the sandbox as the
    // working dir. Added, modified and deleted entries all count.
    // AB#861: except build configuration under bin/ or obj/: the delegate is told to run
    // the tests, and the build writes obj/<project>.nuget.g.props / .targets itself. Those
    // are not trusted either: PurgeBuildOutput removes them after the run.
    private static IEnumerable<string> ProtectedSandboxChanges(IReadOnlyList<FileChange> diff, string sandboxRoot)
        => diff
            .Where(c => ProtectedPaths.IsProtected(sandboxRoot, c.RelativePath) && !ProtectedPaths.IsBuildOutput(c.RelativePath))
            .Select(c => c.RelativePath);

    private readonly record struct ProtectedRestore(IReadOnlyList<string> Changed, IReadOnlyList<string> Failures);

    // The one restore after every run, clean or faulted. The root's protected files are
    // listed on their own, so a walk that fails below the root still puts them back; the
    // build configuration files below it (AB#861) need the walk. It does not throw.
    private static ProtectedRestore RestoreAfterRun(
        IReadOnlyDictionary<string, byte[]?> originals,
        IReadOnlyDictionary<string, string> beforeSandbox,
        string sandboxRoot)
    {
        var restore = RestoreProtected(originals, sandboxRoot);
        var purgeFailures = PurgeBuildOutput(beforeSandbox, sandboxRoot);
        return purgeFailures.Count > 0
            ? new ProtectedRestore(restore.Changed, [.. restore.Failures, .. purgeFailures])
            : restore;
    }

    private static string EscapeReason(IReadOnlyList<string> protectedChanged, IReadOnlyList<string> restoreFailures)
    {
        var reason = "protected path changed: " + string.Join(", ", protectedChanged);
        if (restoreFailures.Count > 0)
        {
            reason += "; protected path restore failed: " + string.Join(", ", restoreFailures);
        }

        return reason;
    }

    private static List<string> ListProtectedRoot(string sandboxRoot)
        => Directory.EnumerateFiles(sandboxRoot, "*", SearchOption.TopDirectoryOnly)
            .Select(Path.GetFileName)
            .OfType<string>()
            .Where(name => ProtectedPaths.IsProtected(sandboxRoot, name))
            .ToList();

    // AB#861: the build configuration files below the sandbox root, '/'-separated. The walk
    // (WorkingTree) skips bin/ and obj/ and does not follow links; a link is left to the diff.
    // A tree too large to walk lists none.
    private static List<string> ListProtectedBelowRoot(string sandboxRoot)
        => WorkingTree.TryEnumerate(sandboxRoot, out var entries)
            ? [.. entries
                .Where(e => e.LinkTarget is null && e.RelativePath.Contains('/', StringComparison.Ordinal) && ProtectedPaths.IsBuildConfig(e.RelativePath))
                .Select(e => e.RelativePath)]
            : [];

    // The sandbox is the contract's real working dir, and the next run reads the
    // fixture marker from it, so the pre-run bytes of every protected file at the
    // sandbox root, and of every build configuration file below it, are kept for a
    // restore. A file that cannot be read keeps null.
    private static Dictionary<string, byte[]?> CaptureProtectedOriginals(string sandboxRoot)
    {
        var originals = new Dictionary<string, byte[]?>(StringComparer.Ordinal);
        foreach (var name in ListProtectedRoot(sandboxRoot).Concat(ListProtectedBelowRoot(sandboxRoot)))
        {
            try
            {
                originals[name] = File.ReadAllBytes(Path.Combine(sandboxRoot, name));
            }
            catch (Exception ex) when (IsRestoreIoFailure(ex))
            {
                originals[name] = null;
            }
        }

        return originals;
    }

    // Best-effort, per file, never throws. Compares a fresh listing with the saved
    // originals: a protected name that was not there before is removed, and an
    // original that is missing or whose bytes differ is recreated. Added names are
    // removed first: on a case-insensitive file system an added case variant is the
    // same file as a deleted original, and removing it after the rewrite would delete
    // the restore. An original that was unreadable before the run is left to the diff.
    // A file below the root is recreated only where its directory still resolves inside
    // the sandbox and the file is not a link, so a restore never writes through one.
    private static ProtectedRestore RestoreProtected(IReadOnlyDictionary<string, byte[]?> originals, string sandboxRoot)
    {
        var changed = new List<string>();
        var failures = new List<string>();
        List<string> present;
        try
        {
            present = ListProtectedRoot(sandboxRoot);
        }
        catch (Exception ex) when (IsRestoreIoFailure(ex))
        {
            failures.Add($"sandbox root could not be listed ({ex.Message})");
            return new ProtectedRestore(changed, failures);
        }

        try
        {
            present.AddRange(ListProtectedBelowRoot(sandboxRoot));
        }
        catch (Exception ex) when (IsRestoreIoFailure(ex))
        {
            failures.Add($"sandbox could not be listed below the root ({ex.Message})");
        }

        foreach (var name in present.Where(n => !originals.ContainsKey(n)))
        {
            changed.Add(name);
            try
            {
                DeleteRestoreTarget(new FileInfo(Path.Combine(sandboxRoot, name)));
            }
            catch (Exception ex) when (IsRestoreIoFailure(ex))
            {
                failures.Add($"{name} ({ex.Message})");
            }
        }

        foreach (var (name, bytes) in originals)
        {
            var path = Path.Combine(sandboxRoot, name);
            var stillPresent = present.Contains(name, StringComparer.Ordinal);
            if (bytes is null)
            {
                if (!stillPresent)
                {
                    changed.Add(name);
                    failures.Add($"{name} (original contents were not readable)");
                }

                continue;
            }

            // AB#852: on Windows a byte-equal file can still carry a named stream the content
            // compare does not see, so it is recreated too; only a byte change counts as changed.
            var intact = stillPresent && ContentEquals(path, bytes);
            if (intact && !OperatingSystem.IsWindows())
            {
                continue;
            }

            var failure = Replace(sandboxRoot, path, bytes, intact);
            if (!intact || failure is not null)
            {
                changed.Add(name);
            }

            if (failure is not null)
            {
                failures.Add($"{name} ({failure})");
            }
        }

        return new ProtectedRestore(changed, failures);
    }

    // AB#861: every file under a bin/ or obj/ directory that the delegate's run added or
    // changed is deleted, and every link there it added (BuildOutputPurge). Best-effort,
    // never throws; a file that cannot be deleted is a failure (an escape).
    private static List<string> PurgeBuildOutput(IReadOnlyDictionary<string, string> before, string sandboxRoot)
        => [.. BuildOutputPurge.Purge(
                sandboxRoot,
                new BuildOutputPurge.Rules(
                    KeepFile: (rel, path) => before.TryGetValue(rel, out var hash) && string.Equals(HashOrNull(path), hash, StringComparison.Ordinal),
                    KeepLink: rel => before.Keys.Any(k => k.StartsWith(rel + "/", StringComparison.Ordinal)),
                    Whole: false))
            .Select(f => f.Listing ? $"{f.RelativePath} could not be listed ({f.Message})" : $"{f.RelativePath} could not be removed ({f.Message})")];

    private static string? HashOrNull(string path)
    {
        try
        {
            return HashFile(path);
        }
        catch (Exception ex) when (IsRestoreIoFailure(ex))
        {
            return null;
        }
    }

    // AB#861 / AB#852: puts one protected file back; null on success, else why it failed. The
    // file's directory must still resolve inside the sandbox (not a junction the agent put in
    // its place), and a missing directory is recreated. The original bytes go to a new temp
    // file beside it, which then replaces whatever is at the path in one rename, so the name
    // is never missing: a failed replace leaves the file as it was. A link is replaced, not
    // written through, a read-only flag cannot refuse the replace, and the new file carries
    // no named stream and none of the attributes the agent set. An intact file keeps its
    // write time, so the restore alone does not make the next build rebuild.
    private static string? Replace(string sandboxRoot, string path, byte[] bytes, bool intact)
    {
        string? temp = null;
        try
        {
            var directory = Path.GetDirectoryName(path);
            if (directory is null)
            {
                return OutsideSandbox;
            }

            Directory.CreateDirectory(directory);
            var realDirectory = WorkingDirPolicy.RealPathOf(directory);
            var realRoot = WorkingDirPolicy.RealPathOf(sandboxRoot);
            if (realDirectory is null || realRoot is null || !WorkingDirPolicy.IsSameOrUnder(realDirectory, realRoot))
            {
                return OutsideSandbox;
            }

            temp = Path.Combine(directory, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.restore");
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
            }

            var target = new FileInfo(path);
            if (intact)
            {
                File.SetLastWriteTimeUtc(temp, target.LastWriteTimeUtc);
            }

            ClearReadOnly(target);
            File.Move(temp, path, overwrite: true);
            temp = null;
            return null;
        }
        catch (Exception ex) when (IsRestoreIoFailure(ex))
        {
            return ex.Message;
        }
        finally
        {
            if (temp is not null)
            {
                _ = TryDelete(temp);
            }
        }
    }

    private const string OutsideSandbox = "its directory no longer resolves inside the sandbox";

    // A link is left as it is (it is replaced or deleted as itself); anything else has its
    // read-only flag cleared, which would otherwise refuse the replace or the delete.
    private static void ClearReadOnly(FileInfo file)
    {
        if (file.Exists && !file.Attributes.HasFlag(FileAttributes.ReparsePoint) && file.Attributes.HasFlag(FileAttributes.ReadOnly))
        {
            file.Attributes &= ~FileAttributes.ReadOnly;
        }
    }

    private static void DeleteRestoreTarget(FileInfo file)
    {
        ClearReadOnly(file);
        file.Delete();
    }

    // A temp file left by a failed replace is not a protected name; failing to remove it
    // does not change the restore's outcome, which is already reported.
    private static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (IsRestoreIoFailure(ex))
        {
            return false;
        }
    }

    private static bool ContentEquals(string path, byte[] expected)
    {
        try
        {
            return File.ReadAllBytes(path).AsSpan().SequenceEqual(expected);
        }
        catch (Exception ex) when (IsRestoreIoFailure(ex))
        {
            return false;
        }
    }

    private static bool IsRestoreIoFailure(Exception ex)
        => ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;

    private static IReadOnlyList<FileChange> DiffTrees(
        IReadOnlyDictionary<string, string> before,
        IReadOnlyDictionary<string, string> after)
    {
        var changes = new List<FileChange>();

        foreach (var (rel, afterHash) in after)
        {
            if (!before.TryGetValue(rel, out var beforeHash))
            {
                changes.Add(new FileChange(rel, FileChangeKind.Added, null, afterHash));
            }
            else if (!string.Equals(beforeHash, afterHash, StringComparison.Ordinal))
            {
                changes.Add(new FileChange(rel, FileChangeKind.Modified, beforeHash, afterHash));
            }
        }

        foreach (var (rel, beforeHash) in before)
        {
            if (!after.ContainsKey(rel))
            {
                changes.Add(new FileChange(rel, FileChangeKind.Deleted, beforeHash, null));
            }
        }

        return changes
            .OrderBy(c => c.RelativePath, StringComparer.Ordinal)
            .ToList();
    }

    private static string HashFile(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(stream));
        }
        catch (IOException)
        {
            // A file that can't be read (locked / vanished mid-snapshot) is hashed as a
            // sentinel so a later read difference still registers as a change.
            return "UNREADABLE";
        }
        catch (UnauthorizedAccessException)
        {
            return "UNREADABLE";
        }
    }

    private static bool IsSameOrUnder(string candidate, string root)
    {
        var c = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate));
        var r = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (string.Equals(c, r, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return c.StartsWith(r + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static bool PathEqualsOrContains(string sandbox, string candidate)
        => string.Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(sandbox)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate)),
            StringComparison.OrdinalIgnoreCase);

    private static string Truncate(string s, int max) =>
        s.Length <= max ? s : s[..max] + "…";

    private static readonly JsonSerializerOptions CliJson = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    internal sealed class DelegateEnvelope
    {
        [JsonPropertyName("type")] public string? Type { get; set; }
        [JsonPropertyName("subtype")] public string? Subtype { get; set; }
        [JsonPropertyName("is_error")] public bool IsError { get; set; }
        [JsonPropertyName("num_turns")] public int NumTurns { get; set; }
        [JsonPropertyName("result")] public string? Result { get; set; }
        [JsonPropertyName("total_cost_usd")] public decimal? TotalCostUsd { get; set; }
    }
}

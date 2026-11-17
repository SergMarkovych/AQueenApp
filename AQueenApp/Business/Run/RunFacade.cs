using System.Text.Json;
using AQueen.App.BackgroundTasks;
using AQueen.App.Business.Project;
using AQueen.App.Data.Projects;
using AQueen.App.Data.Runs;
using AQueen.App.Engine.Deliberation;
using AQueen.App.Engine.Exceptions;
using AQueen.App.Engine.Persistence;
using AQueen.Dto;
using AQueen.Messages;
using AQueen.Types;
using AQueen.Types.Acceptance;
using AQueen.Types.Configurations;
using AQueen.Types.Contracts;
using AQueen.Types.Enums;
using AQueen.Types.Gateway;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AQueen.App.Business.Run
{
    public class RunFacade(
        IRunIndex runIndex,
        RunQueue runQueue,
        RunStore runStore,
        IRunCancellationRegistry cancellation,
        IRunInputAwaiter inputAwaiter,
        IWorkingDirPolicy workingDirPolicy,
        IProjectStore projectStore,
        IRunPhaseRecorder phaseRecorder,
        IRunPauseService pauses,
        ILogger<RunFacade> logger,
        TimeProvider clock = null,
        IShipFolderGate shipGate = null,
        IOptions<FeatureTasksOptions> featureTasks = null,
        ILegacyLedgerGate legacyLedgerGate = null,
        IProjectLifecycleGate lifecycleGate = null,
        IContentStore contentStore = null) : IRunFacade
    {
        // AB#857: how long a repeated Idempotency-Key returns the run it started.
        internal static readonly TimeSpan IdempotencyWindow = TimeSpan.FromHours(24);

        private const int MinIdempotencyKeyLength = 8;
        private const int MaxIdempotencyKeyLength = 64;

        private readonly TimeProvider _clock = clock ?? TimeProvider.System;

        private bool FeatureTasksEnabled => featureTasks?.Value.Enabled == true;

        // Default payload for a domain selected without an explicit payload —
        // the pack rules still get scored; the empty object is opaque to the
        // engine (never deserialized here per ADR-0011).
        private static readonly JsonElement EmptyPayload = JsonDocument.Parse("{}").RootElement;

        public async Task<Result<RunAcceptedMessage>> StartRunAsync(RunRequestDto request, RunSource source = RunSource.Api, Guid? inboxMessageId = null, string idempotencyKey = null)
        {
            var forProject = !string.IsNullOrWhiteSpace(request?.ProjectId);
            if (request is null
                || string.IsNullOrWhiteSpace(request.Goal)
                || (!forProject && string.IsNullOrWhiteSpace(request.WorkingDir)))
            {
                return Result<RunAcceptedMessage>.Fail(
                    "ERRRUN001", forProject ? "goal is required." : "goal and workingDir are required.");
            }

            // AB#857: a repeat is answered from the run it names before anything else is
            // judged, so a retry never depends on the project or folder as they are now.
            if (idempotencyKey is not null)
            {
                if (!IsValidIdempotencyKey(idempotencyKey))
                {
                    return Result<RunAcceptedMessage>.Fail(
                        RunErrorCodes.InvalidIdempotencyKey,
                        $"Idempotency-Key must be {MinIdempotencyKeyLength}-{MaxIdempotencyKeyLength} letters, digits, '-' or '_'.");
                }

                if (runIndex.FindByIdempotencyKey(idempotencyKey) is { } holder)
                {
                    return Replay(holder, request, idempotencyKey);
                }
            }

            var followsRunId = string.IsNullOrWhiteSpace(request.FollowsRunId) ? null : request.FollowsRunId.Trim();
            var followed = followsRunId is null ? null : runIndex.Get(followsRunId);
            if (followsRunId is not null && followed is null)
            {
                return Result<RunAcceptedMessage>.Fail(RunErrorCodes.FollowsRunNotFound, $"followsRunId names no run: {followsRunId}");
            }

            // ADR-0025: a follow-up without a kind continues the kind of the task it follows (Add a
            // feature, or AB#913 Clean up code), as long as feature tasks are on; everything else
            // defaults to fixing a bug.
            TaskKind kind;
            if (string.IsNullOrWhiteSpace(request.Kind))
            {
                kind = followed?.Kind is TaskKind.AddFeature or TaskKind.Refactor && FeatureTasksEnabled ? followed.Kind : TaskKind.FixBug;
            }
            else if (!TaskKindNames.TryParse(request.Kind.Trim(), out kind))
            {
                // AB#913: "clean-up-code" is named only while feature tasks are on; flag off, as before.
                return Result<RunAcceptedMessage>.Fail(
                    RunErrorCodes.UnknownTaskKind,
                    FeatureTasksEnabled
                        ? $"kind must be \"{TaskKindNames.FixBug}\", \"{TaskKindNames.AddFeature}\" or \"{TaskKindNames.Refactor}\"."
                        : $"kind must be \"{TaskKindNames.FixBug}\" or \"{TaskKindNames.AddFeature}\".");
            }
            else if (kind != TaskKind.FixBug && !FeatureTasksEnabled)
            {
                var what = kind == TaskKind.Refactor ? "Cleaning up code" : "Adding a feature";
                return Result<RunAcceptedMessage>.Fail(
                    RunErrorCodes.FeatureTasksOff, $"{what} is turned off on this server. Start the task as \"{TaskKindNames.FixBug}\" instead.");
            }

            var workingDir = request.WorkingDir;
            var channelId = request.ChannelId;
            var requestedMode = request.RunMode;
            string projectId = null;
            string projectFolderKey = null;

            // AB#821: a run for a project works in the project's directory and defaults
            // to its channel and run mode; the policy below still judges that directory.
            if (forProject)
            {
                var project = projectStore.Get(request.ProjectId);
                if (project is null || project.Archived)
                {
                    return ProjectUnavailable(project, request.ProjectId);
                }

                if (!string.IsNullOrWhiteSpace(request.WorkingDir)
                    && !ProjectWorkingDir.AreSame(workingDirPolicy.ResolveRealPath(request.WorkingDir), project.NormalizedWorkingDir))
                {
                    return Result<RunAcceptedMessage>.Fail(
                        ProjectErrorCodes.Invalid, $"workingDir conflicts with the project: {request.WorkingDir} is not {project.WorkingDir}");
                }

                // The folder was keyed when the project was saved; a re-pointed junction /
                // symlink would now send the run (and its attribution) somewhere else.
                if (!ProjectWorkingDir.AreSame(workingDirPolicy.ResolveRealPath(project.WorkingDir), project.NormalizedWorkingDir))
                {
                    logger.LogWarning("Run start rejected: project {ProjectId} folder {WorkingDir} now resolves somewhere else.", project.ProjectId, LogText.Escape(project.WorkingDir));
                    return Result<RunAcceptedMessage>.Fail(
                        RunErrorCodes.WorkingDirNotAllowed, $"the project's folder now resolves somewhere else: {project.WorkingDir}");
                }

                workingDir = project.WorkingDir;
                channelId = string.IsNullOrWhiteSpace(request.ChannelId) ? project.ChannelId : request.ChannelId;
                requestedMode ??= project.DefaultRunMode;
                projectId = project.ProjectId;
                projectFolderKey = project.NormalizedWorkingDir;
            }

            // AB#809: the allowed-roots verdict comes first, so an outside path is refused
            // as outside whether or not it exists (no existence probe for it).
            var verdict = workingDirPolicy.Evaluate(workingDir);
            if (verdict == WorkingDirVerdict.OutsideRoots)
            {
                logger.LogWarning("Run start rejected: workingDir {WorkingDir} is outside the allowed roots.", LogText.Escape(workingDir));
                return Result<RunAcceptedMessage>.Fail(
                    RunErrorCodes.WorkingDirNotAllowed, workingDirPolicy.OutsideRootsMessage(workingDir));
            }

            if (verdict == WorkingDirVerdict.NotFound)
            {
                return Result<RunAcceptedMessage>.Fail(
                    RunErrorCodes.WorkingDirNotFound, $"workingDir does not exist: {workingDir}");
            }

            // AB#820: never where the run's own records live, guard on or off.
            if (workingDirPolicy.RunsRootRefusal(workingDir) is { } runsRootRefusal)
            {
                logger.LogWarning("Run start rejected: workingDir {WorkingDir}: {Reason}", LogText.Escape(workingDir), LogText.Escape(runsRootRefusal.Message));
                return Result<RunAcceptedMessage>.Fail(runsRootRefusal.Code, runsRootRefusal.Message);
            }

            // AB#808: the enum converter also binds integers, so an out-of-range number
            // would register a run that only fails later at dispatch. Reject it up front.
            if (requestedMode is { } runMode && !Enum.IsDefined(runMode))
            {
                return Result<RunAcceptedMessage>.Fail(RunErrorCodes.UnknownRunMode, $"runMode is not a known mode: {runMode}");
            }

            // AB#829, ADR-0025 D2 (AB#884): a folder the run could never pass in is refused before
            // anything is registered or spent. Follow-ups that inherited the kind included; the mode
            // is the one the run registers with (the project's default when the request has none).
            if (StartFolderRefusal(workingDir, kind, requestedMode ?? RunMode.Governed, FeatureTasksEnabled) is { } refusal)
            {
                logger.LogInformation("Run start rejected ({Code}): the {Kind} task could never pass in {WorkingDir}.", refusal.Code, kind, LogText.Escape(workingDir));
                return Result<RunAcceptedMessage>.Fail(refusal.Code, refusal.Message);
            }

            DomainContext domain = null;
            if (!string.IsNullOrWhiteSpace(request.DomainId))
            {
                var payload = request.DomainPayload ?? EmptyPayload;
                domain = new DomainContext(request.DomainId, payload);
            }

            // AB#826: archiving and a folder move check for active runs and write under the
            // project's lifecycle gate, so the archived flag and the folder are read again under it
            // and the run registered before it is let go. Only that read and the registration are held, not the folder checks above.
            var projectHold = projectId is null || lifecycleGate is null
                ? null
                : await lifecycleGate.AcquireAsync(projectId, CancellationToken.None).ConfigureAwait(false);
            RunRecord record;
            try
            {
                if (projectHold is not null)
                {
                    var current = projectStore.Get(projectId);
                    if (current is null || current.Archived)
                    {
                        return ProjectUnavailable(current, projectId);
                    }

                    // The folder the checks above judged is no longer the project's.
                    if (!ProjectWorkingDir.AreSame(current.NormalizedWorkingDir, projectFolderKey))
                    {
                        return Result<RunAcceptedMessage>.Fail(
                            ProjectErrorCodes.Conflict,
                            $"project {projectId} moved to another folder while the task was starting; start the task again.");
                    }
                }

                // ADR-0025 Ship: Keep commits and Discard rewrites the folder's working tree, so a
                // task never starts while one of them holds the folder. The hold covers the
                // registration; after it, the ship side refuses because this run is unfinished.
                using var shipHold = shipGate?.TryEnterStart(workingDir);
                if (shipGate is not null && shipHold is null)
                {
                    return Result<RunAcceptedMessage>.Fail(
                        RunErrorCodes.ShipInProgress, "A Keep or Discard is in progress for this folder. Start the task once it has finished.");
                }

                try
                {
                    record = runIndex.Register(
                        request.Goal, workingDir, channelId, domain, requestedMode ?? RunMode.Governed, projectId, source, inboxMessageId, idempotencyKey, followsRunId, kind);
                }
                catch (DuplicateInboundMessageException ex)
                {
                    logger.LogInformation("Inbound message {MessageId} already started a run; no second run registered.", ex.MessageId);
                    return Result<RunAcceptedMessage>.Fail(
                        RunErrorCodes.DuplicateInboundMessage, $"inbound message {ex.MessageId} has already started a run.");
                }
                catch (DuplicateIdempotencyKeyException)
                {
                    // A concurrent request with the same key committed first: answer as its repeat.
                    return runIndex.FindByIdempotencyKey(idempotencyKey) is { } winner
                        ? Replay(winner, request, idempotencyKey)
                        : Result<RunAcceptedMessage>.Fail(RunErrorCodes.IdempotencyKeyConflict, $"Idempotency-Key {idempotencyKey} is in use; retry the request.");
                }
            }
            finally
            {
                if (projectHold is not null)
                {
                    await projectHold.DisposeAsync().ConfigureAwait(false);
                }
            }

            await runQueue.EnqueueAsync(record.RunId, CancellationToken.None).ConfigureAwait(false);
            logger.LogInformation("Run {RunId} registered and enqueued.", record.RunId);

            return Result<RunAcceptedMessage>.Ok(new RunAcceptedMessage
            {
                RunId = record.RunId,
                Status = record.Status,
            });
        }

        public Task<Result<RunMessage>> GetRunByIdempotencyKeyAsync(string idempotencyKey)
        {
            var record = IsValidIdempotencyKey(idempotencyKey) ? runIndex.FindByIdempotencyKey(idempotencyKey) : null;
            return record is null
                ? Task.FromResult(Result<RunMessage>.Fail(RunErrorCodes.NotFound, "no run was started with that Idempotency-Key."))
                : GetRunAsync(record.RunId);
        }

        public async Task<Result<RunMessage>> GetRunAsync(string runId)
        {
            var record = runIndex.Get(runId);
            if (record is null)
            {
                return Result<RunMessage>.Fail(RunErrorCodes.NotFound, $"run not found: {runId}");
            }

            var attribution = new RunProjectAttribution(projectStore.GetAll(), workingDirPolicy);
            var message = ToMessage(record, attribution);

            // AB#832: display only. A legacy unsigned outcome is still served, flagged false.
            if (record.Outcome is not null && Ulid.TryParse(runId, out var runUlid))
            {
                message.OutcomeVerified = await runStore.VerifyOutcomeAsync(runUlid, CancellationToken.None).ConfigureAwait(false);
            }

            if (record.Status == RunStatus.Stopped
                && string.Equals(record.Error, RunInterruption.ClarifyUndeliverableReason, StringComparison.Ordinal)
                && Ulid.TryParse(runId, out var stoppedUlid))
            {
                message.UndeliveredQuestion = await UndeliveredQuestionAsync(stoppedUlid).ConfigureAwait(false);
            }

            return Result<RunMessage>.Ok(message);
        }

        // AB#905: the question an undeliverable clarify stopped on, so the owner can answer it in
        // the goal. Display only: records that do not verify show no question.
        private async Task<string> UndeliveredQuestionAsync(Ulid runId)
        {
            if (contentStore is null)
            {
                return null;
            }

            try
            {
                return await CompileRecords.ReadLastClarifyQuestionAsync(runStore, contentStore, runId, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is LedgerChainVerificationException or ContentIntegrityException or JsonException)
            {
                logger.LogWarning(ex, "The undelivered question of run {RunId} could not be read; it is not shown.", runId);
                return null;
            }
        }

        public Task<Result<IReadOnlyList<RunMessage>>> GetRunsAsync(string projectId = null, bool activeOnly = false, AcceptanceVerdict? verdict = null)
        {
            var attribution = new RunProjectAttribution(projectStore.GetAll(), workingDirPolicy);
            var messages = new List<RunMessage>();
            foreach (var record in runIndex.GetAll())
            {
                if (activeOnly && !RunInterruption.IsUnfinished(record.Status, record.Error))
                {
                    continue;
                }

                if (projectId is not null && !string.Equals(attribution.ProjectIdOf(record), projectId, StringComparison.Ordinal))
                {
                    continue;
                }

                if (verdict is { } wanted && ServedAcceptance.ForRunStatus(record.Acceptance, record.Status)?.Verdict != wanted)
                {
                    continue;
                }

                messages.Add(ToMessage(record, attribution));
            }

            return Task.FromResult(Result<IReadOnlyList<RunMessage>>.Ok(messages));
        }

        public Task<string> GetChannelIdAsync(string runId)
            => Task.FromResult(runIndex.Get(runId)?.ChannelId);

        // AB#827/#828: a run nothing is executing is stopped here, at once, by a
        // compare-and-swap on its status; a run an executor in this process is driving
        // is cancelled through its token (the same seam as the owner's /control stop) and
        // the executor records Stopped — that response carries Running and the caller
        // polls. A run Stopped/"Interrupted" by a restart, waiting to resume, is live too
        // and is stopped for good the same way. A lost swap means another writer moved the
        // run first, so act on what it is now: Pending or interrupted can only become
        // Running (the executor registers its token before it claims) or final.
        //
        // ADR-0021 D3: a Paused run has no executor either; it is stopped through the pause
        // service, which also sends its completion notice and closes its topic.
        public async Task<Result<RunAcceptedMessage>> CancelAsync(string runId)
        {
            var record = runIndex.Get(runId);
            if (record is null)
            {
                return Result<RunAcceptedMessage>.Fail(RunErrorCodes.NotFound, $"run not found: {runId}");
            }

            if (record.Status == RunStatus.Paused)
            {
                if (await pauses.StopAsync(runId, CancellationToken.None).ConfigureAwait(false))
                {
                    logger.LogInformation("Run {RunId} stopped while paused via the HTTP API.", runId);
                    return Accepted(runId, RunStatus.Stopped);
                }

                record = runIndex.Get(runId);
            }

            return CancelUnpaused(runId, record);
        }

        // AB#857: the answer to a repeated Idempotency-Key — the run it started, if the request
        // is the same one and the key is still in its window. Fields a request leaves out
        // (mode, channel, folder of a project run) took defaults, so only stated ones compare.
        private Result<RunAcceptedMessage> Replay(RunRecord holder, RunRequestDto request, string idempotencyKey)
        {
            if (_clock.GetUtcNow() - holder.CreatedAt > IdempotencyWindow)
            {
                return Result<RunAcceptedMessage>.Fail(
                    RunErrorCodes.IdempotencyKeyConflict, $"Idempotency-Key {idempotencyKey} was used more than {IdempotencyWindow.TotalHours:0} hours ago; send a new key.");
            }

            if (!IsSameRequest(holder, request))
            {
                logger.LogWarning("Run start rejected: Idempotency-Key reused for a different request (run {RunId}).", holder.RunId);
                return Result<RunAcceptedMessage>.Fail(
                    RunErrorCodes.IdempotencyKeyConflict, $"Idempotency-Key {idempotencyKey} was already used for a different request.");
            }

            logger.LogInformation("Run start repeated with its Idempotency-Key; returning run {RunId}.", holder.RunId);
            return Result<RunAcceptedMessage>.Ok(new RunAcceptedMessage
            {
                RunId = holder.RunId,
                Status = holder.Status,
                Replayed = true,
            });
        }

        private const string DotNetOnly = "AQueen works only on .NET projects for now: it needs";

        internal const string EmptyFolderNotYet = "This folder is empty. Starting a new app here isn't available yet; open a folder that already has a .NET project.";

        // Top-level files that say what kind of project a folder without a .NET project is.
        private static readonly (string File, string Language)[] OtherProjectMarkers =
        [
            ("pyproject.toml", "Python"), ("requirements.txt", "Python"), ("setup.py", "Python"),
            ("package.json", "JavaScript"), ("go.mod", "Go"), ("Cargo.toml", "Rust"), ("pom.xml", "Java"), ("build.gradle", "Java"),
        ];

        private static Result<RunAcceptedMessage> ProjectUnavailable(ProjectRecord project, string projectId)
            => Result<RunAcceptedMessage>.Fail(
                ProjectErrorCodes.NotFound,
                project is null
                    ? $"project not found: {projectId}"
                    : $"project {projectId} is archived and cannot start new tasks.");

        // The refusal for a start in workingDir, or null. A Governed run is graded by the folder's
        // tests through dotnet (Planner's default criteria), so it needs a .NET test project. A
        // Baseline (APrime) run has no success-criteria gate, so it has no check the folder could never meet.
        // AB#913: featureTasksEnabled words the empty folder (nothing but .git) as "not yet".
        internal static (string Code, string Message)? StartFolderRefusal(string workingDir, TaskKind kind, RunMode mode, bool featureTasksEnabled = false)
        {
            if (mode == RunMode.APrime)
            {
                return null;
            }

            if (NotDotNetRefusal(workingDir, featureTasksEnabled) is { } notDotNet)
            {
                return (RunErrorCodes.NotDotNetProject, notDotNet);
            }

            return NoTestProjectRefusal(workingDir, kind) is { } noTests ? (RunErrorCodes.NoTestProject, noTests) : null;
        }

        // A folder that cannot be read is left to the test-project discovery below. ADR-0025 D4
        // (AB#913): with feature tasks on, a folder holding nothing but .git is empty (Planner.IsEmptyFolder),
        // and a new app there is "not yet"; with them off the wording is as before.
        private static string NotDotNetRefusal(string workingDir, bool featureTasksEnabled)
        {
            if (Planner.HasDotNetProject(workingDir) is not false)
            {
                return null;
            }

            if (featureTasksEnabled && Planner.IsEmptyFolder(workingDir))
            {
                return EmptyFolderNotYet;
            }

            foreach (var (file, language) in OtherProjectMarkers)
            {
                if (File.Exists(Path.Combine(workingDir, file)))
                {
                    return $"This folder looks like a {language} project (it has {file}). {DotNetOnly} a .sln, .slnx or .csproj file to build and test a change.";
                }
            }

            return Directory.EnumerateFileSystemEntries(workingDir).Any()
                ? $"This folder has no .sln, .slnx or .csproj file. {DotNetOnly} one to build and test a change."
                : $"This folder is empty. {DotNetOnly} a .sln, .slnx or .csproj file to build and test a change.";
        }

        // The planner's test-root discovery decides. A bug fix runs the tests already there, so a
        // root test project without a tests/ folder serves it; a layout that cannot be read refuses
        // only a feature, since a bug fix started there before this check existed.
        private static string NoTestProjectRefusal(string workingDir, TaskKind kind)
        {
            var discovery = Planner.DiscoverTestRoots(workingDir);
            if (!string.IsNullOrEmpty(discovery.Glob))
            {
                return null;
            }

            // AB#913: a clean-up freezes the test roots, so it needs them found, as a feature does.
            var feature = kind == TaskKind.AddFeature;
            var cleanUp = kind == TaskKind.Refactor;
            if (discovery.Glob is null)
            {
                return feature || cleanUp ? $"could not find a test project: {discovery.UnreadableReason}" : null;
            }

            if (discovery.RootTestProjectWithoutTestsFolder)
            {
                return feature
                    ? "This folder's test project has no tests/ folder for new test files, so a new feature can't be proven. Add a tests/ folder or a separate test project, or choose Fix a bug."
                    : cleanUp
                    ? "This folder's test project has no tests/ folder, so its tests can't be kept apart from the code to clean up. Move the tests into a tests/ folder or a separate test project, or choose Fix a bug."
                    : null;
            }

            return feature
                ? "This folder has no test project, so a new feature can't be proven. Add a test project first."
                : cleanUp
                ? "This folder has no test project, so a clean-up can't be checked: AQueen checks that the code still works by running the folder's tests with dotnet test. Add a test project first."
                : "This folder has no test project, so a fix can't be checked: AQueen checks a fix by running the folder's tests with dotnet test. Add a test project first.";
        }

        private static bool IsSameRequest(RunRecord holder, RunRequestDto request)
        {
            var forProject = !string.IsNullOrWhiteSpace(request.ProjectId);
            return string.Equals(holder.Goal, request.Goal, StringComparison.Ordinal)
                && (forProject
                    ? string.Equals(holder.ProjectId, request.ProjectId, StringComparison.Ordinal)
                    : string.Equals(holder.WorkingDir, request.WorkingDir, StringComparison.Ordinal))
                && (request.RunMode is not { } mode || holder.Mode == mode)
                && (string.IsNullOrWhiteSpace(request.ChannelId) || string.Equals(holder.ChannelId, request.ChannelId, StringComparison.Ordinal))
                && string.Equals(holder.FollowsRunId, string.IsNullOrWhiteSpace(request.FollowsRunId) ? null : request.FollowsRunId.Trim(), StringComparison.Ordinal)
                && (string.IsNullOrWhiteSpace(request.Kind) || (TaskKindNames.TryParse(request.Kind.Trim(), out var kind) && holder.Kind == kind))
                && IsSameDomain(holder.Domain, request);
        }

        private static bool IsSameDomain(DomainContext held, RunRequestDto request)
        {
            if (string.IsNullOrWhiteSpace(request.DomainId))
            {
                return held is null;
            }

            return held is not null
                && string.Equals(held.DomainId, request.DomainId, StringComparison.Ordinal)
                && JsonElement.DeepEquals(held.Payload, request.DomainPayload ?? EmptyPayload);
        }

        private static bool IsValidIdempotencyKey(string key)
            => key is { Length: >= MinIdempotencyKeyLength and <= MaxIdempotencyKeyLength }
                && key.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

        private Result<RunAcceptedMessage> CancelUnpaused(string runId, RunRecord record)
        {
            if (record is null)
            {
                return Result<RunAcceptedMessage>.Fail(RunErrorCodes.NotFound, $"run not found: {runId}");
            }

            if (record.Status == RunStatus.Pending)
            {
                if (runIndex.MarkStopped(runId, RunInterruption.StoppedReason, RunStatus.Pending))
                {
                    return StoppedWithoutExecutor(runId, "while queued");
                }

                record = runIndex.Get(runId);
            }

            if (record is not null && record.Status == RunStatus.Stopped && RunInterruption.IsLive(record.Status, record.Error))
            {
                if (runIndex.MarkStopped(runId, RunInterruption.StoppedReason, RunStatus.Stopped))
                {
                    return StoppedWithoutExecutor(runId, "while waiting to resume");
                }

                record = runIndex.Get(runId);
            }

            if (record?.Status == RunStatus.Running)
            {
                if (cancellation.IsRegistered(runId))
                {
                    cancellation.Cancel(runId);
                    logger.LogInformation("Run {RunId} cancellation requested via the HTTP API.", runId);
                    return Accepted(runId, RunStatus.Running);
                }

                if (runIndex.MarkStopped(runId, RunInterruption.StoppedReason, RunStatus.Running))
                {
                    return StoppedWithoutExecutor(runId, "with no executor");
                }

                record = runIndex.Get(runId);
            }

            if (record is null)
            {
                return Result<RunAcceptedMessage>.Fail(RunErrorCodes.NotFound, $"run not found: {runId}");
            }

            return Result<RunAcceptedMessage>.Fail(
                RunErrorCodes.Conflict, $"run {runId} is {record.Status} and cannot be cancelled.");
        }

        // The swap to Stopped won. An executor that registered and claimed the run after
        // the registry check above is still told, through its token; a run that never
        // started has no run tree, so only a run that had started gets the Stopped phase.
        private Result<RunAcceptedMessage> StoppedWithoutExecutor(string runId, string when)
        {
            cancellation.Cancel(runId);
            if (Ulid.TryParse(runId, out var runUlid))
            {
                phaseRecorder.AppendIfRunStarted(runUlid, RunPhase.Stopped);
            }

            logger.LogInformation("Run {RunId} stopped {When} via the HTTP API.", runId, when);
            return Accepted(runId, RunStatus.Stopped);
        }

        private static Result<RunAcceptedMessage> Accepted(string runId, RunStatus status)
            => Result<RunAcceptedMessage>.Ok(new RunAcceptedMessage { RunId = runId, Status = status });

        // ADR-0021 D3: a parked awaiter first, else a Paused run, else a conflict. A Paused
        // run that cannot resume (expired, working tree changed, ledger failed) is a conflict
        // carrying the reason.
        public async Task<Result> AnswerAsync(string runId, string answer)
        {
            if (runIndex.Get(runId) is null)
            {
                return Result.Fail(RunErrorCodes.NotFound, $"run not found: {runId}");
            }

            if (string.IsNullOrWhiteSpace(answer))
            {
                return Result.Fail(RunErrorCodes.AnswerRequired, "answer is required.");
            }

            // ADR-0022 Phase 4: a compile clarify steers the contract, so only the run's owner
            // channel may answer it; this endpoint has no auth yet.
            if (inputAwaiter.IsOwnerChannelOnly(runId))
            {
                return Result.Fail(RunErrorCodes.OwnerChannelOnly, $"run {runId} is waiting on a contract clarification, which only its owner channel can answer.");
            }

            // TryResolve is false when nothing is parked for the run, or the question
            // was already answered / timed out / cancelled.
            if (inputAwaiter.TryResolve(runId, answer))
            {
                logger.LogInformation("Run {RunId} resumed with an answer via the HTTP API.", runId);
                return Result.Ok();
            }

            var resume = await pauses.ResumeAsync(runId, answer, CancellationToken.None).ConfigureAwait(false);
            switch (resume.Status)
            {
                case RunResumeStatus.Resumed or RunResumeStatus.AlreadyAnswered:
                    logger.LogInformation("Paused run {RunId} resumed with an answer via the HTTP API.", runId);
                    return Result.Ok();
                case RunResumeStatus.NotPaused:
                    return Result.Fail(RunErrorCodes.Conflict, $"run {runId} has no pending question to answer.");
                default:
                    return Result.Fail(RunErrorCodes.Conflict, resume.Message);
            }
        }

        public async Task<Result<IReadOnlyList<ExecutionLedgerEntry>>> GetLedgerAsync(string runId, CancellationToken ct = default)
        {
            if (!Ulid.TryParse(runId, out var runUlid) || runIndex.Get(runId) is null)
            {
                return Result<IReadOnlyList<ExecutionLedgerEntry>>.Fail(
                    RunErrorCodes.NotFound, $"run not found: {runId}");
            }

            // No ledger yet (run still Pending, or it stopped before any step) reads as [].
            var ledgerPath = Path.Combine(runStore.RunDirectory(runUlid), "ledger.jsonl");
            var entries = await RunArtifactReader.ReadJsonLinesAsync<ExecutionLedgerEntry>(ledgerPath, ct).ConfigureAwait(false);

            return Result<IReadOnlyList<ExecutionLedgerEntry>>.Ok(entries);
        }

        public async Task<Result<FeatureProofRecord>> GetFeatureProofAsync(string runId, CancellationToken ct = default)
        {
            if (!Ulid.TryParse(runId, out var runUlid) || runIndex.Get(runId) is null)
            {
                return Result<FeatureProofRecord>.Fail(RunErrorCodes.NotFound, $"run not found: {runId}");
            }

            try
            {
                var proof = await runStore.ReadFeatureProofAsync(runUlid, ct).ConfigureAwait(false);
                return proof is null
                    ? Result<FeatureProofRecord>.Fail(RunErrorCodes.NotAvailable, $"run {runId} has no feature proof.")
                    : Result<FeatureProofRecord>.Ok(proof);
            }
            catch (LedgerChainVerificationException ex)
            {
                logger.LogWarning(ex, "Ledger of run {RunId} does not verify; its feature proof is not served.", runId);
                return Result<FeatureProofRecord>.Fail(RunErrorCodes.ProofUnverified,
                    "This task's records do not verify, so its test proof is not shown.");
            }
        }

        public async Task<Result<RunContractMessage>> GetContractAsync(string runId, CancellationToken ct = default)
        {
            if (!Ulid.TryParse(runId, out var runUlid) || runIndex.Get(runId) is not { } record)
            {
                return Result<RunContractMessage>.Fail(RunErrorCodes.NotFound, $"run not found: {runId}");
            }

            var contractPath = Path.Combine(runStore.RunDirectory(runUlid), "contract.json");
            var contract = await RunArtifactReader.ReadJsonAsync<ExecutionContract>(contractPath, ct).ConfigureAwait(false);
            if (contract is not null)
            {
                return Result<RunContractMessage>.Ok(RunDetailProjection.ToContractMessage(contract));
            }

            // AB#905: a refused compile seals nothing; what it drafted is served, flagged refused.
            // Only a run already failed by a refusal is read: it has no journal writer left, and a
            // dashboard poll must never contend with a live run's journal append.
            if (record.Status != RunStatus.Failed
                || record.Error is null
                || !record.Error.StartsWith(ContractRefusedException.ReasonPrefix, StringComparison.Ordinal))
            {
                return Result<RunContractMessage>.Fail(RunErrorCodes.NotAvailable, $"run {runId} has no sealed contract yet.");
            }

            IReadOnlyList<RefusedDraftCriterion> drafted;
            try
            {
                drafted = await CompileRecords.ReadRefusedDraftAsync(runStore, runUlid, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is JournalVerificationException or JsonException)
            {
                logger.LogWarning(ex, "The refused draft of run {RunId} could not be read; it is not shown.", runId);
                drafted = null;
            }

            return drafted is { Count: > 0 }
                ? Result<RunContractMessage>.Ok(RunDetailProjection.ToRefusedContractMessage(record.Goal, drafted))
                : Result<RunContractMessage>.Fail(RunErrorCodes.NotAvailable, $"run {runId} has no sealed contract yet.");
        }

        public async Task<Result<RunAcceptanceMessage>> GetAcceptanceAsync(string runId, CancellationToken ct = default)
        {
            if (!Ulid.TryParse(runId, out var runUlid) || runIndex.Get(runId) is not { } record)
            {
                return Result<RunAcceptanceMessage>.Fail(RunErrorCodes.NotFound, $"run not found: {runId}");
            }

            var served = (await ServedAcceptance.ReadAsync(runStore, runUlid, record.Acceptance, legacyLedgerGate, ct).ConfigureAwait(false))?.ForRunStatus(record.Status);
            if (served is null)
            {
                return Result<RunAcceptanceMessage>.Fail(
                    RunErrorCodes.NotAvailable, $"run {runId} has no acceptance decision.");
            }

            return Result<RunAcceptanceMessage>.Ok(RunDetailProjection.ToAcceptanceMessage(served.Decision));
        }

        public async Task<Result<RunAgentsMessage>> GetAgentsAsync(string runId, CancellationToken ct = default)
        {
            if (!Ulid.TryParse(runId, out var runUlid) || runIndex.Get(runId) is null)
            {
                return Result<RunAgentsMessage>.Fail(RunErrorCodes.NotFound, $"run not found: {runId}");
            }

            // Appended live by JsonlAuditor; no file yet reads as no calls.
            var callsPath = Path.Combine(runStore.RunDirectory(runUlid), "model-calls.jsonl");
            var calls = await RunArtifactReader.ReadJsonLinesAsync<ModelCallAuditRow>(callsPath, ct).ConfigureAwait(false);

            return Result<RunAgentsMessage>.Ok(RunDetailProjection.ToAgentsMessage(calls));
        }

        public async Task<Result<RunDiffMessage>> GetDiffAsync(string runId, CancellationToken ct = default)
        {
            if (!Ulid.TryParse(runId, out var runUlid) || runIndex.Get(runId) is null)
            {
                return Result<RunDiffMessage>.Fail(RunErrorCodes.NotFound, $"run not found: {runId}");
            }

            var diffPath = Path.Combine(runStore.RunDirectory(runUlid), "diff.json");
            var snapshot = await RunArtifactReader.ReadJsonAsync<DiffSnapshot>(diffPath, ct).ConfigureAwait(false);
            if (snapshot is null)
            {
                return Result<RunDiffMessage>.Fail(RunErrorCodes.NotAvailable, $"run {runId} has no diff yet.");
            }

            return Result<RunDiffMessage>.Ok(RunDetailProjection.ToDiffMessage(snapshot));
        }

        public Task<Result<RunProgressMessage>> GetProgressAsync(string runId, CancellationToken ct = default)
        {
            if (!Ulid.TryParse(runId, out var runUlid) || runIndex.Get(runId) is null)
            {
                return Task.FromResult(
                    Result<RunProgressMessage>.Fail(RunErrorCodes.NotFound, $"run not found: {runId}"));
            }

            // Only through RunStore.TryReadProgress: it opens with FileShare.ReadWrite |
            // FileShare.Delete, so this read never blocks the engine's atomic swap of
            // progress.json — any other reader can make that swap throw on Windows.
            var progress = runStore.TryReadProgress(runUlid);
            if (progress is null)
            {
                return Task.FromResult(Result<RunProgressMessage>.Fail(
                    RunErrorCodes.NotAvailable, $"run {runId} has recorded no stage yet."));
            }

            return Task.FromResult(Result<RunProgressMessage>.Ok(RunDetailProjection.ToProgressMessage(progress)));
        }

        private RunMessage ToMessage(RunRecord record, RunProjectAttribution attribution)
        {
            inputAwaiter.TryGetPendingQuestion(record.RunId, out var pendingQuestion);
            if (record.Pause is { } pause)
            {
                pendingQuestion ??= pause.Question;
            }
            var projectId = attribution.ProjectIdOf(record);

            // AB#821: progress.json is read only through TryReadProgress (it shares the
            // file with the concurrent writer's swap) and only while the run is live.
            RunPhase? currentPhase = null;
            if (record.Status is (RunStatus.Pending or RunStatus.Running) && Ulid.TryParse(record.RunId, out var runUlid))
            {
                currentPhase = runStore.TryReadProgress(runUlid)?.Phase;
            }

            var acceptance = ServedAcceptance.ForRunStatus(record.Acceptance, record.Status);
            return new RunMessage
            {
                RunId = record.RunId,
                Status = record.Status,
                Goal = record.Goal,
                WorkingDir = record.WorkingDir,
                Mode = record.Mode,
                CreatedAt = record.CreatedAt,
                CompletedAt = record.CompletedAt,
                Outcome = record.Outcome,
                Error = record.Error,
                PendingQuestion = pendingQuestion,
                PauseExpiresAt = record.Pause?.ExpiresAt,
                ProjectId = projectId,
                ProjectName = attribution.Find(projectId)?.Name,
                CurrentPhase = currentPhase,
                Source = record.Source,
                ChannelId = string.IsNullOrWhiteSpace(record.ChannelId) ? null : record.ChannelId,
                Verdict = acceptance?.Verdict,
                VerdictReason = acceptance?.Reason,
                EvidencePresent = acceptance?.EvidencePresent,
                FollowsRunId = record.FollowsRunId,
                Kind = record.Kind,
                ShipState = record.Ship?.State,
                ShipBranch = record.Ship?.Branch,
                ShipBaseBranch = record.Ship?.BaseBranch,
                ShippedAt = record.Ship?.ShippedAt,
            };
        }
    }
}

using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using AQueen.App.Business.Run;
using AQueen.App.Data.Projects;
using AQueen.App.Data.Runs;
using AQueen.Dto;
using AQueen.Messages;
using AQueen.Types.Configurations;
using AQueen.Types.Enums;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AQueen.App.Business.Project
{
    public class ProjectFacade(
        IProjectStore projectStore,
        IRunIndex runIndex,
        IWorkingDirPolicy workingDirPolicy,
        IUncommittedChangesProbe changesProbe,
        IProjectLifecycleGate lifecycleGate,
        IOptions<ProjectsOptions> projectsOptions,
        ILogger<ProjectFacade> logger) : IProjectFacade
    {
        private const int MaxNameLength = 100;
        private const int MaxChannelIdLength = 100;
        private const int MaxWorkingDirLength = 1000;
        private const string InvalidNameCharactersMessage = "name must not contain control, invisible formatting or invalid characters.";

        // AB#826: the store bounds the listing. It keeps non-archived projects first, then newer
        // ones — the order attribution prefers — so a project the cap leaves out never takes a
        // folder's runs from a listed one, and the listed task stats match those over every project.
        public Task<Result<IReadOnlyList<ProjectMessage>>> GetProjectsAsync(bool includeArchived)
        {
            var projects = projectStore.List(includeArchived, projectsOptions.Value.MaxListed);
            var stats = TaskStats(projects);
            IReadOnlyList<ProjectMessage> messages = projects
                .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(p => p.Name, StringComparer.Ordinal)
                .Select(p => ToMessage(p, stats))
                .ToList();

            return Task.FromResult(Result<IReadOnlyList<ProjectMessage>>.Ok(messages));
        }

        public Task<Result<ProjectMessage>> GetProjectAsync(string projectId)
        {
            var project = projectStore.Get(projectId);
            if (project is null)
            {
                return Task.FromResult(NotFound<ProjectMessage>(projectId));
            }

            var projects = projectStore.GetAll();
            return Task.FromResult(Result<ProjectMessage>.Ok(ToMessage(project, TaskStats(projects))));
        }

        public Task<Result<ProjectMessage>> CreateProjectAsync(ProjectRequestDto request)
        {
            var draft = Validate(request);
            if (!draft.IsSuccess)
            {
                return Task.FromResult(Result<ProjectMessage>.Fail(draft.Error.Code, draft.Error.Message));
            }

            var write = projectStore.Create(draft.Value);
            if (write.Status != ProjectWriteStatus.Saved)
            {
                return Task.FromResult(WriteFailure(write, null, draft.Value));
            }

            logger.LogInformation("Project {ProjectId} created: {ProjectName}.", write.Project.ProjectId, LogText.Escape(write.Project.Name));

            // A new project already owns the earlier runs in its directory.
            var projects = projectStore.GetAll();
            return Task.FromResult(Result<ProjectMessage>.Ok(ToMessage(write.Project, TaskStats(projects))));
        }

        public async Task<Result<ProjectMessage>> UpdateProjectAsync(string projectId, ProjectRequestDto request)
        {
            var existing = projectStore.Get(projectId);
            if (existing is null)
            {
                return NotFound<ProjectMessage>(projectId);
            }

            var draft = Validate(request);
            if (!draft.IsSuccess)
            {
                return Result<ProjectMessage>.Fail(draft.Error.Code, draft.Error.Message);
            }

            // AB#826: a folder move's active-runs check and its write hold the project's
            // lifecycle gate, as archiving does, so a run start cannot register in the old folder.
            ProjectWriteResult write;
            var hold = await lifecycleGate.AcquireAsync(existing.ProjectId, CancellationToken.None).ConfigureAwait(false);
            await using (hold.ConfigureAwait(false))
            {
                // Read again under the gate: another update may have moved it since.
                var current = projectStore.Get(projectId);
                if (current is null)
                {
                    return NotFound<ProjectMessage>(projectId);
                }

                // Moving the project to another folder: its live tasks would keep running in
                // the old one, so refuse; otherwise pin its folder-only history first, as
                // archiving does, so the old runs stay its own.
                List<string> pinRunIds = null;
                if (!ProjectWorkingDir.AreSame(current.NormalizedWorkingDir, draft.Value.NormalizedWorkingDir))
                {
                    var (active, folderOnly) = FolderHistory(current);
                    if (active > 0)
                    {
                        return Result<ProjectMessage>.Fail(
                            ProjectErrorCodes.Conflict,
                            $"project {projectId} has {active} pending or running task(s); its folder cannot change until they finish.");
                    }

                    pinRunIds = folderOnly;
                }

                write = projectStore.Update(projectId, draft.Value, pinRunIds);
            }

            if (write.Status != ProjectWriteStatus.Saved)
            {
                return WriteFailure(write, projectId, draft.Value);
            }

            logger.LogInformation("Project {ProjectId} updated.", projectId);
            var projects = projectStore.GetAll();
            return Result<ProjectMessage>.Ok(ToMessage(write.Project, TaskStats(projects)));
        }

        public async Task<Result> ArchiveProjectAsync(string projectId)
        {
            var project = projectStore.Get(projectId);
            if (project is null)
            {
                return Result.Fail(ProjectErrorCodes.NotFound, $"project not found: {projectId}");
            }

            // AB#826: the check and the write hold the project's lifecycle gate, which a run
            // start for it holds from its archived check to its registration.
            var hold = await lifecycleGate.AcquireAsync(project.ProjectId, CancellationToken.None).ConfigureAwait(false);
            await using (hold.ConfigureAwait(false))
            {
                // Any active run blocks the archive; the runs it owns only by folder are
                // pinned to it, so a project created later for the same folder does not take
                // over its history.
                var (active, pinRunIds) = FolderHistory(project);
                if (active > 0)
                {
                    return Result.Fail(
                        ProjectErrorCodes.Conflict,
                        $"project {projectId} has {active} pending or running task(s); stop them before archiving.");
                }

                if (!projectStore.Archive(projectId, pinRunIds))
                {
                    return Result.Fail(ProjectErrorCodes.NotFound, $"project not found: {projectId}");
                }
            }

            logger.LogInformation("Project {ProjectId} archived.", projectId);
            return Result.Ok();
        }

        // The project's runs: how many are Pending / Running, and the finished ones it
        // owns only by folder (no ProjectId) — the runs pinning writes before the
        // project lets go of its folder (archive, or an update that moves it).
        private (int Active, List<string> FolderOnlyRunIds) FolderHistory(ProjectRecord project)
        {
            var attribution = new RunProjectAttribution(projectStore.GetAll(), workingDirPolicy);
            var active = 0;
            var folderOnly = new List<string>();
            foreach (var run in runIndex.GetAll())
            {
                if (!string.Equals(attribution.ProjectIdOf(run), project.ProjectId, StringComparison.Ordinal))
                {
                    continue;
                }

                // ADR-0021 D3: a Paused run is unfinished too, so it blocks the archive / folder move.
                if (run.Status is RunStatus.Pending or RunStatus.Running or RunStatus.Paused)
                {
                    active++;
                }
                else if (string.IsNullOrEmpty(run.ProjectId))
                {
                    folderOnly.Add(run.RunId);
                }
            }

            return (active, folderOnly);
        }

        // Trims name and channelId; the working dir goes through the same policy a run
        // start applies (allowed roots first, then existence).
        private Result<ProjectDraft> Validate(ProjectRequestDto request)
        {
            if (request is null)
            {
                return Result<ProjectDraft>.Fail(ProjectErrorCodes.Invalid, "name and workingDir are required.");
            }

            if (!TryNormalizeName(request.Name, out var name))
            {
                return Result<ProjectDraft>.Fail(ProjectErrorCodes.Invalid, InvalidNameCharactersMessage);
            }

            if (string.IsNullOrEmpty(name) || name.Length > MaxNameLength)
            {
                return Result<ProjectDraft>.Fail(
                    ProjectErrorCodes.Invalid, $"name is required and must be at most {MaxNameLength} characters.");
            }

            // Control and format (bidi override, zero-width) characters would let two
            // names look identical, or a name rewrite the text around it.
            if (HasControlOrFormatCharacters(name))
            {
                return Result<ProjectDraft>.Fail(ProjectErrorCodes.Invalid, InvalidNameCharactersMessage);
            }

            var channelId = string.IsNullOrWhiteSpace(request.ChannelId) ? null : request.ChannelId.Trim();
            if (channelId?.Length > MaxChannelIdLength)
            {
                return Result<ProjectDraft>.Fail(
                    ProjectErrorCodes.Invalid, $"channelId must be at most {MaxChannelIdLength} characters.");
            }

            // The channel is copied onto every run started for the project and written to
            // logs, so it gets the same character rule as the name.
            if (channelId is not null && HasControlOrFormatCharacters(channelId))
            {
                return Result<ProjectDraft>.Fail(
                    ProjectErrorCodes.Invalid, "channelId must not contain control or invisible formatting characters.");
            }

            // The enum converter also binds integers; reject an out-of-range one here.
            if (request.DefaultRunMode is { } mode && !Enum.IsDefined(mode))
            {
                return Result<ProjectDraft>.Fail(ProjectErrorCodes.Invalid, $"defaultRunMode is not a known mode: {mode}");
            }

            // ADR-0023: a hint is low, medium or high; blocked is refused at the contract, not hinted.
            if (request.DefaultRiskHint is { } hint && (hint == RiskClass.Blocked || !Enum.IsDefined(hint)))
            {
                return Result<ProjectDraft>.Fail(
                    ProjectErrorCodes.Invalid, $"defaultRiskHint must be low, medium or high: {hint}");
            }

            // ADR-0021 D3: a pause lasts at least a day and at most a year.
            if (request.PauseTtlDays is { } ttlDays && ttlDays is < 1 or > RunPause.MaxTtlDays)
            {
                return Result<ProjectDraft>.Fail(
                    ProjectErrorCodes.Invalid, $"pauseTtlDays must be between 1 and {RunPause.MaxTtlDays}: {ttlDays}");
            }

            var workingDir = request.WorkingDir;
            if (string.IsNullOrWhiteSpace(workingDir))
            {
                return Result<ProjectDraft>.Fail(RunErrorCodes.WorkingDirNotFound, "workingDir is required.");
            }

            if (workingDir.Length > MaxWorkingDirLength)
            {
                return Result<ProjectDraft>.Fail(
                    ProjectErrorCodes.Invalid, $"workingDir must be at most {MaxWorkingDirLength} characters.");
            }

            // A relative dir would mean whatever the host's current directory is at the
            // time — different after a restart from elsewhere.
            if (!Path.IsPathFullyQualified(workingDir))
            {
                return Result<ProjectDraft>.Fail(
                    ProjectErrorCodes.Invalid, $"workingDir must be an absolute path: {workingDir}");
            }

            // Projects are local folders. A share can alias a local directory in ways no
            // path string reveals (\\localhost\c$\x is C:\x), which would defeat the
            // one-project-per-directory rule; refused before any probe of the share.
            if (WorkingDirPolicy.IsNetworkPath(workingDir))
            {
                return Result<ProjectDraft>.Fail(
                    ProjectErrorCodes.Invalid, "Network paths are not supported for projects; use a local folder.");
            }

            var verdict = workingDirPolicy.Evaluate(workingDir);
            if (verdict == WorkingDirVerdict.OutsideRoots)
            {
                logger.LogWarning("Project rejected: workingDir {WorkingDir} is outside the allowed roots.", LogText.Escape(workingDir));
                return Result<ProjectDraft>.Fail(
                    RunErrorCodes.WorkingDirNotAllowed, workingDirPolicy.OutsideRootsMessage(workingDir));
            }

            // The key is the real path the policy judged, so a junction / symlink and its
            // target are one directory; an unresolvable path is refused, not keyed lexically.
            var key = workingDirPolicy.ResolveRealPath(workingDir);
            if (verdict == WorkingDirVerdict.NotFound || key is null)
            {
                return Result<ProjectDraft>.Fail(RunErrorCodes.WorkingDirNotFound, $"workingDir does not exist: {workingDir}");
            }

            // AB#820: a project's runs would work where their own records live.
            if (workingDirPolicy.RunsRootRefusal(workingDir) is { } runsRootRefusal)
            {
                logger.LogWarning("Project rejected: workingDir {WorkingDir}: {Reason}", LogText.Escape(workingDir), LogText.Escape(runsRootRefusal.Message));
                return Result<ProjectDraft>.Fail(runsRootRefusal.Code, runsRootRefusal.Message);
            }

            var absoluteDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workingDir));
            return Result<ProjectDraft>.Ok(
                new ProjectDraft(name, absoluteDir, key, channelId, request.DefaultRunMode ?? RunMode.Governed, request.DefaultRiskHint, request.PauseTtlDays));
        }

        private static bool HasControlOrFormatCharacters(string value)
            => value.EnumerateRunes().Any(r => Rune.GetUnicodeCategory(r) is UnicodeCategory.Control or UnicodeCategory.Format);

        // Trimmed and NFC-normalized, so composed and decomposed spellings of a name are
        // one name for the uniqueness check. False for text that is not valid Unicode
        // (a lone surrogate).
        private static bool TryNormalizeName(string name, out string normalized)
        {
            normalized = name?.Trim();
            if (string.IsNullOrEmpty(normalized))
            {
                return true;
            }

            try
            {
                normalized = normalized.Normalize(NormalizationForm.FormC);
                return true;
            }
            catch (ArgumentException)
            {
                normalized = null;
                return false;
            }
        }

        // The caller's own path is not echoed back; the project holding it is named.
        private static Result<ProjectMessage> WriteFailure(ProjectWriteResult write, string projectId, ProjectDraft draft) => write.Status switch
        {
            ProjectWriteStatus.NotFound => NotFound<ProjectMessage>(projectId),
            ProjectWriteStatus.NameTaken => Result<ProjectMessage>.Fail(
                ProjectErrorCodes.Conflict, $"a project named \"{draft.Name}\" already exists."),
            _ => Result<ProjectMessage>.Fail(
                ProjectErrorCodes.Conflict, $"workingDir is already used by project \"{write.Holder.Name}\"."),
        };

        // AB#857: the run start's own folder checks come first (allowed roots, and the folder
        // still resolving where it did when the project was saved), so git only ever runs
        // in a folder a run for this project could work in.
        public async Task<Result<ProjectWorkingTreeMessage>> GetWorkingTreeAsync(string projectId, CancellationToken ct = default)
        {
            var project = projectStore.Get(projectId);
            if (project is null)
            {
                return NotFound<ProjectWorkingTreeMessage>(projectId);
            }

            var usable = workingDirPolicy.Evaluate(project.WorkingDir) == WorkingDirVerdict.Allowed
                && ProjectWorkingDir.AreSame(workingDirPolicy.ResolveRealPath(project.WorkingDir), project.NormalizedWorkingDir);
            var dirty = usable
                ? await changesProbe.HasUncommittedChangesAsync(project.WorkingDir, ct).ConfigureAwait(false)
                : null;
            return Result<ProjectWorkingTreeMessage>.Ok(new ProjectWorkingTreeMessage { HasUncommittedChanges = dirty });
        }

        private static Result<T> NotFound<T>(string projectId)
            => Result<T>.Fail(ProjectErrorCodes.NotFound, $"project not found: {projectId}");

        // Active (Pending / Running) count and latest CreatedAt per project id, over
        // every run attributed to a project.
        private Dictionary<string, ProjectTaskStats> TaskStats(IReadOnlyList<ProjectRecord> projects)
        {
            var attribution = new RunProjectAttribution(projects, workingDirPolicy);
            var stats = new Dictionary<string, ProjectTaskStats>(StringComparer.Ordinal);
            foreach (var run in runIndex.GetAll())
            {
                var projectId = attribution.ProjectIdOf(run);
                if (projectId is null)
                {
                    continue;
                }

                stats.TryGetValue(projectId, out var current);
                var active = run.Status is RunStatus.Pending or RunStatus.Running or RunStatus.Paused ? 1 : 0;
                stats[projectId] = new ProjectTaskStats(
                    current.Active + active,
                    current.LastTaskAt is { } last && last >= run.CreatedAt ? last : run.CreatedAt);
            }

            return stats;
        }

        private static ProjectMessage ToMessage(ProjectRecord project, Dictionary<string, ProjectTaskStats> stats)
        {
            stats.TryGetValue(project.ProjectId, out var projectStats);
            return new ProjectMessage
            {
                ProjectId = project.ProjectId,
                Name = project.Name,
                WorkingDir = project.WorkingDir,
                ChannelId = project.ChannelId,
                DefaultRunMode = project.DefaultRunMode,
                DefaultRiskHint = project.DefaultRiskHint,
                PauseTtlDays = project.PauseTtlDays,
                CreatedAt = project.CreatedAt,
                Archived = project.Archived,
                ActiveTaskCount = projectStats.Active,
                LastTaskAt = projectStats.LastTaskAt,
            };
        }

        [StructLayout(LayoutKind.Auto)]
        private readonly record struct ProjectTaskStats(int Active, DateTimeOffset? LastTaskAt);
    }
}

using AQueen.App.Business.Run;
using AQueen.App.Data.Projects;
using AQueen.App.Data.Runs;

namespace AQueen.App.Business.Project
{
    // AB#821: which project a run belongs to. The project it was started for wins;
    // a run started without one belongs to the project whose directory key
    // (IWorkingDirPolicy.ResolveRealPath) its working dir resolves to, preferring a
    // non-archived project, then the most recently created. Built once per request
    // from the (few) stored projects; each distinct run directory is resolved once.
    internal sealed class RunProjectAttribution
    {
        private readonly IWorkingDirPolicy _workingDirPolicy;
        private readonly Dictionary<string, ProjectRecord> _byId = new(StringComparer.Ordinal);
        private readonly Dictionary<string, ProjectRecord> _byWorkingDir = new(ProjectWorkingDir.Comparer);
        private readonly Dictionary<string, string> _keyByRunDir = new(StringComparer.Ordinal);

        public RunProjectAttribution(IEnumerable<ProjectRecord> projects, IWorkingDirPolicy workingDirPolicy)
        {
            ArgumentNullException.ThrowIfNull(projects);
            ArgumentNullException.ThrowIfNull(workingDirPolicy);
            _workingDirPolicy = workingDirPolicy;

            // Later entries overwrite earlier ones, so the preferred project is last.
            foreach (var project in projects.OrderByDescending(p => p.Archived).ThenBy(p => p.CreatedAt))
            {
                _byId[project.ProjectId] = project;
                _byWorkingDir[project.NormalizedWorkingDir] = project;
            }
        }

        // Null when the run belongs to no project.
        public string ProjectIdOf(RunRecord run)
        {
            ArgumentNullException.ThrowIfNull(run);

            if (!string.IsNullOrEmpty(run.ProjectId))
            {
                return run.ProjectId;
            }

            if (_byWorkingDir.Count == 0 || string.IsNullOrWhiteSpace(run.WorkingDir))
            {
                return null;
            }

            // A project key is never a network path (projects refuse them), so a run on a
            // share is attributed to no project without resolving — no SMB traffic per poll.
            if (!_keyByRunDir.TryGetValue(run.WorkingDir, out var key))
            {
                key = WorkingDirPolicy.IsNetworkPath(run.WorkingDir) ? null : _workingDirPolicy.ResolveRealPath(run.WorkingDir);
                _keyByRunDir[run.WorkingDir] = key;
            }

            return key is not null && _byWorkingDir.TryGetValue(key, out var project) ? project.ProjectId : null;
        }

        public ProjectRecord Find(string projectId)
            => projectId is not null && _byId.TryGetValue(projectId, out var project) ? project : null;
    }
}

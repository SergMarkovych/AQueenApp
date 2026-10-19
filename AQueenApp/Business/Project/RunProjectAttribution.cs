using AQueen.App.Data.Projects;
using AQueen.App.Data.Runs;

namespace AQueen.App.Business.Project
{
    // AB#821: which project a run belongs to. The project it was started for wins;
    // a run started without one belongs to the project whose normalized working dir
    // it ran in, preferring a non-archived project, then the most recently created.
    // Built once per request from the (few) stored projects.
    internal sealed class RunProjectAttribution
    {
        private readonly Dictionary<string, ProjectRecord> _byId = new(StringComparer.Ordinal);
        private readonly Dictionary<string, ProjectRecord> _byWorkingDir = new(ProjectWorkingDir.Comparer);

        public RunProjectAttribution(IEnumerable<ProjectRecord> projects)
        {
            ArgumentNullException.ThrowIfNull(projects);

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

            var workingDir = ProjectWorkingDir.Normalize(run.WorkingDir);
            return workingDir is not null && _byWorkingDir.TryGetValue(workingDir, out var project)
                ? project.ProjectId
                : null;
        }

        public ProjectRecord Find(string projectId)
            => projectId is not null && _byId.TryGetValue(projectId, out var project) ? project : null;
    }
}

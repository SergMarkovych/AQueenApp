using AQueen.App.Data.Runs;
using AQueen.App.Engine.Deliberation;
using AQueen.Types.Enums;
using AQueen.Types.Ids;

namespace AQueen.App.Data.Projects
{
    // Only a run registered for a project gets its hint; a run attributed to a project by
    // folder alone never asked for the project's defaults.
    public sealed class ProjectRiskHintSource(IRunIndex runIndex, IProjectStore projectStore) : IRunRiskHintSource
    {
        public RiskClass? OwnerHintFor(Ulid runId)
        {
            var projectId = runIndex.Get(runId.Value)?.ProjectId;
            return projectId is null ? null : projectStore.Get(projectId)?.DefaultRiskHint;
        }
    }
}

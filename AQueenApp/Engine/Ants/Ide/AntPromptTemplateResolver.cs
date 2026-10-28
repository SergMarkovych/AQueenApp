using AQueen.Types.Configurations;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using Microsoft.Extensions.Options;

namespace AQueen.App.Engine.Ants.Ide;

// Defense in depth: a run stored as AddFeature still gets the FixBug template once the flag is
// off, so turning the flag off restores today's prompts for every run, resumed ones included.
public sealed class AntPromptTemplateResolver(IRunTaskKindSource taskKinds, IOptions<FeatureTasksOptions> options) : IAntPromptTemplateResolver
{
    public static IAntPromptTemplate FixBug { get; } = new FixBugPromptTemplate();

    public static IAntPromptTemplate AddFeature { get; } = new AddFeaturePromptTemplate();

    public IAntPromptTemplate For(TaskKind kind)
        => kind == TaskKind.AddFeature && options.Value.Enabled ? AddFeature : FixBug;

    public IAntPromptTemplate ForRun(Ulid runId) => For(taskKinds.KindFor(runId));
}

using AQueen.App.Engine.Exceptions;
using AQueen.Types.Configurations;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using Microsoft.Extensions.Options;

namespace AQueen.App.Engine.Ants.Ide;

// A run started as AddFeature after the flag was turned off is sealed as FixBug before its first
// step; a run already sealed as AddFeature stops instead (For throws).
public sealed class AntPromptTemplateResolver(IRunTaskKindSource taskKinds, IOptions<FeatureTasksOptions> options) : IAntPromptTemplateResolver
{
    public static IAntPromptTemplate FixBug { get; } = new FixBugPromptTemplate();

    private static readonly IAntPromptTemplate AddFeatureWithTests = new AddFeaturePromptTemplate(testsCanBeAdded: true);

    private static readonly IAntPromptTemplate AddFeatureTestsFrozen = new AddFeaturePromptTemplate(testsCanBeAdded: false);

    // The template of a kind, without the flag check.
    public static IAntPromptTemplate Template(TaskKind kind, bool testsCanBeAdded)
        => kind == TaskKind.AddFeature ? (testsCanBeAdded ? AddFeatureWithTests : AddFeatureTestsFrozen) : FixBug;

    public TaskKind KindFor(Ulid runId)
        => taskKinds.KindFor(runId) == TaskKind.AddFeature && options.Value.Enabled ? TaskKind.AddFeature : TaskKind.FixBug;

    public IAntPromptTemplate For(TaskKind sealedKind, bool testsCanBeAdded)
        => sealedKind == TaskKind.AddFeature && !options.Value.Enabled
            ? throw new FeatureTasksTurnedOffException()
            : Template(sealedKind, testsCanBeAdded);
}

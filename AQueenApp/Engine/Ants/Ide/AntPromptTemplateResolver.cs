using AQueen.App.Engine.Exceptions;
using AQueen.Types.Configurations;
using AQueen.Types.Enums;
using AQueen.Types.Ids;
using Microsoft.Extensions.Options;

namespace AQueen.App.Engine.Ants.Ide;

// Fail-closed: a run started as AddFeature never runs under bug-fix rules. With the flag off it
// throws FeatureTasksTurnedOffException, whether it is not sealed yet (KindFor) or sealed (For).
public sealed class AntPromptTemplateResolver(IRunTaskKindSource taskKinds, IOptions<FeatureTasksOptions> options) : IAntPromptTemplateResolver
{
    public static IAntPromptTemplate FixBug { get; } = new FixBugPromptTemplate();

    private static readonly IAntPromptTemplate AddFeatureWithTests = new AddFeaturePromptTemplate(testsCanBeAdded: true);

    private static readonly IAntPromptTemplate AddFeatureTestsFrozen = new AddFeaturePromptTemplate(testsCanBeAdded: false);

    // The template of a kind, without the flag check.
    public static IAntPromptTemplate Template(TaskKind kind, bool testsCanBeAdded)
        => kind == TaskKind.AddFeature ? (testsCanBeAdded ? AddFeatureWithTests : AddFeatureTestsFrozen) : FixBug;

    public TaskKind KindFor(Ulid runId)
        => taskKinds.KindFor(runId) switch
        {
            TaskKind.AddFeature when options.Value.Enabled => TaskKind.AddFeature,
            TaskKind.AddFeature => throw new FeatureTasksTurnedOffException(),
            _ => TaskKind.FixBug,
        };

    public IAntPromptTemplate For(TaskKind sealedKind, bool testsCanBeAdded)
        => sealedKind == TaskKind.AddFeature && !options.Value.Enabled
            ? throw new FeatureTasksTurnedOffException()
            : Template(sealedKind, testsCanBeAdded);
}

using AQueen.Types.Enums;
using AQueen.Types.Ids;

namespace AQueen.App.Engine.Ants.Ide;

// ADR-0025 D2/D3: the task kind a run is sealed with, and the prompt template for a sealed kind.
public interface IAntPromptTemplateResolver
{
    // The kind a run not sealed yet is sealed with: AddFeature for a run started as "Add a feature"
    // while FeatureTasks:Enabled is on, FixBug otherwise. A run started as "Add a feature" with the
    // flag now off throws FeatureTasksTurnedOffException.
    TaskKind KindFor(Ulid runId);

    // The template for a sealed kind and the contract's test-edit allowance. A sealed AddFeature
    // with the flag now off throws FeatureTasksTurnedOffException: it never runs under bug-fix rules.
    IAntPromptTemplate For(TaskKind sealedKind, bool testsCanBeAdded);
}

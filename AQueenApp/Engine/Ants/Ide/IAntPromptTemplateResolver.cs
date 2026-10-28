using AQueen.Types.Enums;
using AQueen.Types.Ids;

namespace AQueen.App.Engine.Ants.Ide;

// ADR-0025 D3: picks the prompt template for a task kind. "Add a feature" is used only while
// FeatureTasks:Enabled is on; any other kind, or the flag off, gets "Fix a bug".
public interface IAntPromptTemplateResolver
{
    IAntPromptTemplate For(TaskKind kind);

    // The template for the kind the run was started with.
    IAntPromptTemplate ForRun(Ulid runId);
}

using AQueen.Types.Enums;

namespace AQueen.App.Engine.Deliberation;

// ADR-0025 D2 (AB#913): what the proposer knows about the folder at preview time. FolderEmpty: it
// holds nothing but .git (Planner.IsEmptyFolder). BaselineRedTests: the listed tests the run-start
// test run failed; empty when none failed or the run could not be read (BaselineUnavailable).
public sealed record TaskKindFacts(bool FolderEmpty, bool HasDotNetProject, IReadOnlyList<string> BaselineRedTests, bool BaselineUnavailable);

// ADR-0025 AD-4 (AB#913): the proposed kind and why, in the owner's words. NotYet: the folder asks for
// a kind that is not built yet (New app), so Kind is null.
public sealed record TaskKindProposal(TaskKind? Kind, string Reason, bool NotYet);

// ADR-0025 D2 (AB#913): proposes the task kind from the goal and the folder's facts. Pure: no I/O.
public interface ITaskKindProposer
{
    TaskKindProposal Propose(string intent, TaskKindFacts facts);
}

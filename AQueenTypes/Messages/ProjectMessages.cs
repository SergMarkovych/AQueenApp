using AQueen.Types.Enums;

namespace AQueen.Messages
{
    // AB#821: GET /api/projects[/{projectId}] body. A project names a working
    // directory (and optionally an owner channel and a default run mode) so runs can
    // be started "for a project" and the run list can say who is doing what.
    public class ProjectMessage
    {
        // ULID canonical form, 26 chars.
        public string ProjectId { get; set; }

        public string Name { get; set; }

        public string WorkingDir { get; set; }

        public string ChannelId { get; set; }

        public RunMode DefaultRunMode { get; set; }

        // ADR-0023: the owner's risk hint for runs started for the project; null => none.
        public RiskClass? DefaultRiskHint { get; set; }

        // ADR-0021 D3: days a paused run stays resumable; null => the default (7).
        public int? PauseTtlDays { get; set; }

        public DateTimeOffset CreatedAt { get; set; }

        // Archived projects keep their run history but cannot start new runs.
        public bool Archived { get; set; }

        // Runs attributed to the project that are Pending, Running or Paused.
        public int ActiveTaskCount { get; set; }

        // CreatedAt of the project's most recent run; null when it has none.
        public DateTimeOffset? LastTaskAt { get; set; }
    }

    // AB#857: GET /api/projects/{projectId}/working-tree body — whether the project's
    // folder has changes git has not committed (staged, unstaged or untracked), read with
    // a hardened `git status`. Null when it could not be told: not a git work tree, git
    // missing or slow, or a folder the run policy would refuse.
    public class ProjectWorkingTreeMessage
    {
        public bool? HasUncommittedChanges { get; set; }
    }
}

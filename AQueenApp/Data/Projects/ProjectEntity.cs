using AQueen.Types.Enums;

namespace AQueen.App.Data.Projects
{
    // AB#821: EF entity for a project — a named working directory runs can be
    // started for. Never deleted: archiving keeps run history attributable.
    public class ProjectEntity
    {
        // ULID canonical form, 26 chars. Primary key.
        public string Id { get; set; }

        public string Name { get; set; }

        // The directory as an absolute path (full path, trailing separator trimmed);
        // runs started for the project use it.
        public string WorkingDir { get; set; }

        // IWorkingDirPolicy.ResolveRealPath(WorkingDir): the uniqueness and run-attribution key.
        public string NormalizedWorkingDir { get; set; }

        public string ChannelId { get; set; }

        // Persisted as the enum string, like RunEntity.Mode.
        public RunMode DefaultRunMode { get; set; }

        // ADR-0023: the owner's default risk hint; null is no hint.
        public RiskClass? DefaultRiskHint { get; set; }

        // ADR-0021 D3: days a paused run started for the project stays resumable; null is
        // the default (RunPause.DefaultTtl).
        public int? PauseTtlDays { get; set; }

        public DateTimeOffset CreatedAt { get; set; }

        public bool Archived { get; set; }
    }
}

using AQueen.App.Data.Host;
using AQueen.App.Data.Projects;
using AQueen.App.Data.Runs;
using AQueen.Types.Acceptance;
using Microsoft.EntityFrameworkCore;

namespace AQueen.App.Data
{
    // EF Core context for the AQueen run index. Holds the queryable Run table (and,
    // AB#821, the Project table runs can be started for);
    // the ExecutionLedger and model-call audit stay on disk as JSONL (the
    // hybrid-persistence decision — EF for the index, JSONL for the trail).
    public class AQueenContext : DbContext
    {
        public AQueenContext(DbContextOptions<AQueenContext> options) : base(options)
        {
        }

        public DbSet<RunEntity> Runs { get; set; }

        public DbSet<ProjectEntity> Projects { get; set; }

        public DbSet<RunBindingEntity> RunBindings { get; set; }

        public DbSet<InboxReceiptEntity> InboxReceipts { get; set; }

        // AB#888: write-once host facts (the run-bound ledger cutover).
        public DbSet<HostMetadataEntity> HostMetadata { get; set; }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            // No HasDefaultSchema — the SQLite provider does not support schemas.
            modelBuilder.Entity<RunEntity>(entity =>
            {
                entity.ToTable("Run");
                entity.HasKey(x => x.RunId);
                entity.Property(x => x.RunId).HasMaxLength(26);
                entity.Property(x => x.Goal).HasMaxLength(2000);
                entity.Property(x => x.WorkingDir).HasMaxLength(1000);
                entity.Property(x => x.ChannelId).HasMaxLength(200);
                entity.Property(x => x.Status).HasConversion<string>().HasMaxLength(20);
                entity.Property(x => x.Mode).HasConversion<string>().HasMaxLength(20);
                entity.Property(x => x.ProjectId).HasMaxLength(26);
                entity.Property(x => x.Source).HasConversion<string>().HasMaxLength(20);
                entity.Property(x => x.PausedQuestion).HasMaxLength(4000);
                entity.Property(x => x.PauseFingerprint).HasMaxLength(100);
                entity.Property(x => x.Verdict).HasConversion<string>().HasMaxLength(20);
                entity.Property(x => x.VerdictReason).HasMaxLength(RunAcceptanceSummary.MaxReasonLength);
                entity.HasIndex(x => x.Status);
                entity.HasIndex(x => x.CreatedAt);
                entity.HasIndex(x => x.ProjectId);

                // AB#857: the unique index is the idempotency guard (SQLite lets NULLs repeat).
                entity.Property(x => x.IdempotencyKey).HasMaxLength(64);
                entity.Property(x => x.FollowsRunId).HasMaxLength(26);
                entity.Property(x => x.Kind).HasConversion<string>().HasMaxLength(20);
                entity.HasIndex(x => x.IdempotencyKey).IsUnique();

                // ADR-0025 Ship: 255 is git's practical ref-name length; a commit id is 40
                // (SHA-1) or 64 (SHA-256) hex characters.
                entity.Property(x => x.ShipState).HasConversion<string>().HasMaxLength(20);
                entity.Property(x => x.ShipBranch).HasMaxLength(255);
                entity.Property(x => x.ShipBaseBranch).HasMaxLength(255);
                entity.Property(x => x.ShipCommit).HasMaxLength(64);

                // AB#824: the longest member name (DelegateRestoreFailed) is 21 characters.
                entity.Property(x => x.StopReason).HasConversion<string>().HasMaxLength(30);
            });

            // AB#821: no unique index on Name or NormalizedWorkingDir — both are unique
            // only among non-archived projects, enforced by EfProjectStore.
            modelBuilder.Entity<ProjectEntity>(entity =>
            {
                entity.ToTable("Project");
                entity.HasKey(x => x.Id);
                entity.Property(x => x.Id).HasMaxLength(26);
                entity.Property(x => x.Name).IsRequired().HasMaxLength(100);
                entity.Property(x => x.WorkingDir).IsRequired().HasMaxLength(1000);
                entity.Property(x => x.NormalizedWorkingDir).IsRequired().HasMaxLength(1000);
                entity.Property(x => x.ChannelId).HasMaxLength(100);
                entity.Property(x => x.DefaultRunMode).HasConversion<string>().HasMaxLength(20);
                entity.Property(x => x.DefaultRiskHint).HasConversion<string>().HasMaxLength(20);
            });

            // ADR-0021 D1: the (channel, thread) index serves inbound topic routing.
            modelBuilder.Entity<RunBindingEntity>(entity =>
            {
                entity.ToTable("RunBinding");
                entity.HasKey(x => x.RunId);
                entity.Property(x => x.RunId).HasMaxLength(26);
                entity.Property(x => x.ChannelId).IsRequired().HasMaxLength(200);
                entity.HasIndex(x => new { x.ChannelId, x.ThreadId });
            });

            // ADR-0021 D2: the MessageId primary key is the dedupe guard; the
            // ProcessedAtUtc index serves the retention prune.
            modelBuilder.Entity<InboxReceiptEntity>(entity =>
            {
                entity.ToTable("InboxReceipt");
                entity.HasKey(x => x.MessageId);
                entity.Property(x => x.MessageId).ValueGeneratedNever();
                entity.Property(x => x.Kind).HasConversion<string>().HasMaxLength(20);
                entity.Property(x => x.RunId).HasMaxLength(26);
                entity.HasIndex(x => x.ProcessedAtUtc);
            });

            // AB#888: the Key primary key is the write-once guard (INSERT OR IGNORE).
            modelBuilder.Entity<HostMetadataEntity>(entity =>
            {
                entity.ToTable("HostMetadata");
                entity.HasKey(x => x.Key);
                entity.Property(x => x.Key).HasMaxLength(HostMetadataEntity.MaxKeyLength);
                entity.Property(x => x.Value).IsRequired().HasMaxLength(HostMetadataEntity.MaxValueLength);
            });
        }
    }
}

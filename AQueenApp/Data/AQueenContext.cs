using AQueen.App.Data.Runs;
using Microsoft.EntityFrameworkCore;

namespace AQueen.App.Data
{
    // EF Core context for the AQueen run index. Holds the queryable Run table;
    // the ExecutionLedger and model-call audit stay on disk as JSONL (the
    // hybrid-persistence decision — EF for the index, JSONL for the trail).
    public class AQueenContext : DbContext
    {
        public AQueenContext(DbContextOptions<AQueenContext> options) : base(options)
        {
        }

        public DbSet<RunEntity> Runs { get; set; }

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
                entity.HasIndex(x => x.Status);
                entity.HasIndex(x => x.CreatedAt);
            });
        }
    }
}

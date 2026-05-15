using Microsoft.EntityFrameworkCore;

namespace AQueen.App.Data
{
    // EF Core context for the AQueen run index. Empty at Phase D — the HTTP
    // surface uses an in-memory IRunIndex. Phase E adds the Run entity + DbSet
    // and swaps the in-memory index for an EF-backed one.
    public class AQueenContext : DbContext
    {
        public AQueenContext(DbContextOptions<AQueenContext> options) : base(options)
        {
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.HasDefaultSchema("aqueen");
        }
    }
}

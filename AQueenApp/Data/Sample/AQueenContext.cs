using AQueen.App.Types;
using Microsoft.EntityFrameworkCore;

namespace AQueen.App.Data
{
    public class AQueenContext : DbContext
    {
        public AQueenContext(DbContextOptions<AQueenContext> options) : base(options)
        {
        }

        public DbSet<Sample> Sample { get; set; }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.HasDefaultSchema("aqueen");

            modelBuilder.Entity<Sample>().ToTable("Sample").HasKey(x => x.Id);
            modelBuilder.Entity<Sample>().HasIndex(x => x.Code).IsUnique();
        }
    }
}

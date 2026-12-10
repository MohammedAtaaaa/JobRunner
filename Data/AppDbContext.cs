using JobRunner.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace JobRunner.Api.Data;

public class AppDbContext : DbContext
{
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) { }

    public DbSet<Job> Jobs => Set<Job>();
    public DbSet<RecurringJob> RecurringJobs => Set<RecurringJob>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Job>(e =>
        {
            e.HasKey(j => j.Id);
            e.Property(j => j.Type).HasMaxLength(100).IsRequired();
            e.Property(j => j.Status).HasMaxLength(20).IsRequired();
            e.Property(j => j.LockedBy).HasMaxLength(100);
            e.Property(j => j.IdempotencyKey).HasMaxLength(200);

            e.HasIndex(j => new { j.Status, j.RunAt });
            e.HasIndex(j => j.IdempotencyKey)
                .IsUnique()
                .HasFilter("\"IdempotencyKey\" IS NOT NULL");
        });

        modelBuilder.Entity<RecurringJob>(e =>
        {
            e.HasKey(r => r.Id);
            e.Property(r => r.Name).HasMaxLength(100).IsRequired();
            e.Property(r => r.Cron).HasMaxLength(100).IsRequired();
            e.Property(r => r.Type).HasMaxLength(100).IsRequired();

            e.HasIndex(r => r.Name).IsUnique();
            e.HasIndex(r => new { r.Enabled, r.NextRunAt });
        });
    }
}

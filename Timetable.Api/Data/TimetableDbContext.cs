using Microsoft.EntityFrameworkCore;

namespace Timetable.Api.Data;

public sealed class TimetableDbContext(DbContextOptions<TimetableDbContext> options) : DbContext(options)
{
    public DbSet<TimetableRunEntity> TimetableRuns => Set<TimetableRunEntity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var run = modelBuilder.Entity<TimetableRunEntity>();
        run.ToTable("timetable_runs");
        run.HasKey(entity => entity.Id);
        run.Property(entity => entity.Status).HasMaxLength(32).IsRequired();
        run.Property(entity => entity.Payload).HasColumnType("jsonb").IsRequired();
        run.Property(entity => entity.CreatedAt).HasColumnType("timestamp with time zone");
        run.HasIndex(entity => entity.CreatedAt);
    }
}

public sealed class TimetableRunEntity
{
    public Guid Id { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string Status { get; set; } = "";
    public bool Success { get; set; }
    public string Payload { get; set; } = "";
}

using Microsoft.EntityFrameworkCore;

namespace Monitor.Worker.Data;

// These mappings intentionally match Sensor.Api so both processes use the same SQLite file.
public sealed class WorkerDbContext(DbContextOptions<WorkerDbContext> options) : DbContext(options)
{
    public DbSet<WorkerSensorEntity> Sensors => Set<WorkerSensorEntity>();
    public DbSet<WorkerSensorReadingEntity> SensorReadings => Set<WorkerSensorReadingEntity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<WorkerSensorEntity>(entity =>
        {
            entity.ToTable("Sensors");
            entity.HasKey(s => s.Id);
            entity.Property(s => s.Name).IsRequired().HasMaxLength(100);
            entity.Property(s => s.Type).IsRequired().HasMaxLength(50);
            entity.Property(s => s.Location).IsRequired().HasMaxLength(100);
            entity.Property(s => s.CreatedAt).HasConversion(
                value => value,
                value => DateTime.SpecifyKind(value, DateTimeKind.Utc));
        });
        modelBuilder.Entity<WorkerSensorReadingEntity>(entity =>
        {
            entity.ToTable("SensorReadings");
            entity.HasKey(r => r.Id);
            entity.HasIndex(r => new { r.SensorId, r.RecordedAt });
            entity.Property(r => r.RecordedAt).HasConversion(
                value => value,
                value => DateTime.SpecifyKind(value, DateTimeKind.Utc));
            entity.HasOne(r => r.Sensor).WithMany(s => s.Readings).HasForeignKey(r => r.SensorId).OnDelete(DeleteBehavior.Cascade);
        });
    }
}

public sealed class WorkerSensorEntity
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Type { get; set; } = string.Empty;
    public string Location { get; set; } = string.Empty;
    public double MinThreshold { get; set; }
    public double MaxThreshold { get; set; }
    public DateTime CreatedAt { get; set; }
    public List<WorkerSensorReadingEntity> Readings { get; set; } = [];
}

public sealed class WorkerSensorReadingEntity
{
    public Guid Id { get; set; }
    public Guid SensorId { get; set; }
    public double Value { get; set; }
    public DateTime RecordedAt { get; set; }
    public string SensorName { get; set; } = string.Empty;
    public double MinThreshold { get; set; }
    public double MaxThreshold { get; set; }
    public bool IsAlert { get; set; }
    public string? AlertMessage { get; set; }
    public string Severity { get; set; } = "Normal";
    public WorkerSensorEntity? Sensor { get; set; }
}

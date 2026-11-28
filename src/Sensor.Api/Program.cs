using Microsoft.EntityFrameworkCore;
using Sensor.Api.Data;
using Sensor.Api.Messaging;
using Shared.Contracts;

var builder = WebApplication.CreateBuilder(args);
var databaseConnection = builder.Configuration.GetConnectionString("DefaultConnection") ?? "Data Source=data/iot-monitoring.db";
var databaseFile = databaseConnection.StartsWith("Data Source=", StringComparison.OrdinalIgnoreCase)
    ? databaseConnection["Data Source=".Length..].Trim()
    : databaseConnection;
if (!Path.IsPathRooted(databaseFile))
    databaseFile = Path.GetFullPath(Path.Combine(builder.Environment.ContentRootPath, "..", "..", databaseFile));
var databasePath = $"Data Source={databaseFile}";
var dataDirectory = Path.GetDirectoryName(databaseFile);
if (!string.IsNullOrWhiteSpace(dataDirectory)) Directory.CreateDirectory(dataDirectory);

builder.Services.AddDbContext<AppDbContext>(options => options.UseSqlite(databasePath));
builder.Services.AddSingleton<RabbitMqPublisher>();
builder.Services.AddHealthChecks();

var app = builder.Build();

using (var scope = app.Services.CreateScope())
    await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.EnsureCreatedAsync();

app.MapHealthChecks("/health");
app.MapGet("/", () => Results.Ok(new { service = "IoT Sensor Monitoring API", status = "Running", timestampUtc = DateTime.UtcNow }));

app.MapGet("/sensors", async (string? keyword, AppDbContext db) =>
{
    var query = db.Sensors.AsNoTracking();
    if (!string.IsNullOrWhiteSpace(keyword))
    {
        var term = keyword.Trim().ToLower();
        query = query.Where(s => s.Name.ToLower().Contains(term) || s.Location.ToLower().Contains(term));
    }

    var sensors = await query.OrderBy(s => s.Name)
        .Select(s => new SensorDto(s.Id, s.Name, s.Type, s.Location, s.MinThreshold, s.MaxThreshold, s.CreatedAt))
        .ToListAsync();
    return Results.Ok(sensors);
});

app.MapGet("/sensors/{id:guid}", async (Guid id, AppDbContext db) =>
{
    var sensor = await db.Sensors.AsNoTracking().Where(s => s.Id == id)
        .Select(s => new SensorDto(s.Id, s.Name, s.Type, s.Location, s.MinThreshold, s.MaxThreshold, s.CreatedAt))
        .FirstOrDefaultAsync();
    return sensor is null ? Results.NotFound(new ApiError("SENSOR_NOT_FOUND", $"Sensor {id} was not found.")) : Results.Ok(sensor);
});

app.MapPost("/sensors", async (CreateSensorRequest req, AppDbContext db) =>
{
    if (string.IsNullOrWhiteSpace(req.Name) || string.IsNullOrWhiteSpace(req.Type) || string.IsNullOrWhiteSpace(req.Location))
        return Results.BadRequest(new ApiError("INVALID_SENSOR", "Name, type and location are required."));
    if (!double.IsFinite(req.MinThreshold) || !double.IsFinite(req.MaxThreshold) || req.MinThreshold >= req.MaxThreshold)
        return Results.BadRequest(new ApiError("INVALID_THRESHOLD", "Thresholds must be finite and minimum must be less than maximum."));

    var sensor = new SensorEntity
    {
        Id = Guid.NewGuid(), Name = req.Name.Trim(), Type = req.Type.Trim(), Location = req.Location.Trim(),
        MinThreshold = req.MinThreshold, MaxThreshold = req.MaxThreshold, CreatedAt = DateTime.UtcNow
    };
    db.Sensors.Add(sensor);
    await db.SaveChangesAsync();
    var dto = new SensorDto(sensor.Id, sensor.Name, sensor.Type, sensor.Location, sensor.MinThreshold, sensor.MaxThreshold, sensor.CreatedAt);
    return Results.Created($"/sensors/{sensor.Id}", dto);
});

app.MapPost("/sensors/{id:guid}/readings", async (Guid id, CreateReadingRequest req, AppDbContext db, RabbitMqPublisher publisher, CancellationToken ct) =>
{
    if (!double.IsFinite(req.Value)) return Results.BadRequest(new ApiError("INVALID_READING", "Reading value must be a finite number."));
    var exists = await db.Sensors.AnyAsync(s => s.Id == id, ct);
    if (!exists) return Results.NotFound(new ApiError("SENSOR_NOT_FOUND", $"Sensor {id} was not found."));

    var correlationId = Guid.NewGuid();
    var recordedAt = req.RecordedAt?.ToUniversalTime() ?? DateTime.UtcNow;
    await publisher.PublishReadingAsync(new SensorReadingReceivedEvent(correlationId, id, req.Value, recordedAt), ct);
    return Results.Accepted($"/sensors/{id}/readings/latest", new { correlationId, status = "Queued", sensorId = id, req.Value, recordedAt });
});

app.MapGet("/sensors/{id:guid}/readings/latest", async (Guid id, AppDbContext db) =>
{
    var reading = await db.SensorReadings.AsNoTracking().Where(r => r.SensorId == id)
        .OrderByDescending(r => r.RecordedAt).Select(r => new SensorReadingDto(r.Id, r.SensorId, r.Value, r.RecordedAt,
            r.IsAlert, r.AlertMessage, r.SensorName, r.MinThreshold, r.MaxThreshold, r.Severity)).FirstOrDefaultAsync();
    return reading is null ? Results.NotFound(new ApiError("READING_NOT_FOUND", "No reading has been processed for this sensor.")) : Results.Ok(reading);
});

app.MapGet("/sensors/{id:guid}/readings", async (Guid id, DateTime? from, DateTime? to, AppDbContext db) =>
{
    if (from.HasValue && to.HasValue && from.Value > to.Value)
        return Results.BadRequest(new ApiError("INVALID_TIME_RANGE", "from must be earlier than or equal to to."));
    if (!await db.Sensors.AnyAsync(s => s.Id == id)) return Results.NotFound(new ApiError("SENSOR_NOT_FOUND", $"Sensor {id} was not found."));

    var query = db.SensorReadings.AsNoTracking().Where(r => r.SensorId == id);
    if (from.HasValue) query = query.Where(r => r.RecordedAt >= from.Value.ToUniversalTime());
    if (to.HasValue) query = query.Where(r => r.RecordedAt <= to.Value.ToUniversalTime());
    var readings = await query.OrderByDescending(r => r.RecordedAt).Take(500)
        .Select(r => new SensorReadingDto(r.Id, r.SensorId, r.Value, r.RecordedAt,
            r.IsAlert, r.AlertMessage, r.SensorName, r.MinThreshold, r.MaxThreshold, r.Severity)).ToListAsync();
    return Results.Ok(readings);
});

app.Run();

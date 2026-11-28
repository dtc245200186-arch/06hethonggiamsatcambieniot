using Monitor.Worker;
using Monitor.Worker.Data;
using Microsoft.EntityFrameworkCore;

var builder = Host.CreateApplicationBuilder(args);
var databaseConnection = builder.Configuration.GetConnectionString("DefaultConnection") ?? "Data Source=data/iot-monitoring.db";
var databaseFile = databaseConnection.StartsWith("Data Source=", StringComparison.OrdinalIgnoreCase)
    ? databaseConnection["Data Source=".Length..].Trim()
    : databaseConnection;
if (!Path.IsPathRooted(databaseFile))
    databaseFile = Path.GetFullPath(Path.Combine(builder.Environment.ContentRootPath, "..", "..", databaseFile));
var databasePath = $"Data Source={databaseFile}";
var dataDirectory = Path.GetDirectoryName(databaseFile);
if (!string.IsNullOrWhiteSpace(dataDirectory)) Directory.CreateDirectory(dataDirectory);
builder.Services.AddDbContextFactory<WorkerDbContext>(options => options.UseSqlite(databasePath));
builder.Services.AddHostedService<Worker>();

var host = builder.Build();
host.Run();

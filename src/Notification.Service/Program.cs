using Notification.Service;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSignalR();
builder.Services.AddHealthChecks();
builder.Services.AddHostedService<NotificationConsumer>();

var app = builder.Build();
app.MapGet("/", () => Results.Ok(new { service = "IoT Notification Service", hub = "/hubs/notifications", status = "Running" }));
app.MapHealthChecks("/health");
app.MapHub<NotificationHub>("/hubs/notifications");
app.Run();

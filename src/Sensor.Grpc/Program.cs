using Sensor.Grpc;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(options => options.ListenLocalhost(5278, listen => listen.Protocols = Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols.Http2));
builder.Services.AddHttpClient("SensorApi", client => client.BaseAddress = new Uri(builder.Configuration["SensorApi:BaseAddress"] ?? "http://localhost:5277"));
builder.Services.AddGrpc();

var app = builder.Build();
app.MapGrpcService<SensorMonitoringService>();
app.MapGet("/", () => "IoT Sensor Monitoring gRPC service (HTTP/2)");
app.Run();

using Grpc.Core;
using Grpc.Net.Client;
using Sensor.Grpc;

var address = args.ElementAtOrDefault(0) ?? "http://localhost:5278";
using var channel = GrpcChannel.ForAddress(address);
var client = new SensorMonitoring.SensorMonitoringClient(channel);
Console.WriteLine($"gRPC IoT client -> {address}");

try
{
    var sensor = await client.RegisterSensorAsync(new RegisterSensorRequest { Name = $"GrpcLab-{Environment.MachineName}", Type = "Temperature", Location = "Lab A", MinThreshold = 15, MaxThreshold = 35 });
    Console.WriteLine($"REGISTER id={sensor.Id} range=[{sensor.MinThreshold}, {sensor.MaxThreshold}]");
    var id = sensor.Id;

    foreach (var value in new[] { 22.5, 36.0, 42.5 })
    {
        try
        {
            var result = await client.SubmitReadingAsync(new SubmitReadingRequest { SensorId = id, Value = value, RecordedAtUtc = DateTime.UtcNow.ToString("O") }, deadline: DateTime.UtcNow.AddSeconds(2));
            Console.WriteLine($"SUBMIT value={value} status={result.Status} exceeds={result.ExceedsThreshold} severity={result.Severity} correlation={result.CorrelationId}");
        }
        catch (RpcException ex) { PrintError($"SUBMIT value={value}", ex); }
    }

    foreach (var value in new[] { 22.5, 36.0, 42.5 })
    {
        var check = await client.CheckThresholdAsync(new CheckThresholdRequest { SensorId = id, Value = value });
        Console.WriteLine($"CHECK value={value} exceeds={check.ExceedsThreshold} severity={check.Severity}; {check.Message}");
    }
    Console.WriteLine("Waiting up to 8 s for the RabbitMQ Worker to persist the submitted readings...");
    ReadingReply? latest = null;
    var stopAt = DateTime.UtcNow.AddSeconds(8);
    while (DateTime.UtcNow < stopAt)
    {
        try { latest = await client.GetLatestReadingAsync(new SensorRequest { SensorId = id }, deadline: DateTime.UtcNow.AddSeconds(2)); break; }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.NotFound) { await Task.Delay(300); }
    }
    if (latest is not null) Console.WriteLine($"LATEST value={latest.Value} severity={latest.Severity} at={latest.RecordedAtUtc}");
    else Console.WriteLine("LATEST not yet persisted; check that Monitor.Worker and RabbitMQ are running.");

    var history = await client.GetReadingHistoryAsync(new HistoryRequest { SensorId = id, Limit = 20 });
    Console.WriteLine($"HISTORY count={history.Readings.Count}: {string.Join(", ", history.Readings.Select(r => $"{r.Value}/{r.Severity}"))}");

    try { await client.RegisterSensorAsync(new RegisterSensorRequest { Name = "", Type = "Temperature", Location = "Lab", MinThreshold = 15, MaxThreshold = 35 }); }
    catch (RpcException ex) { PrintError("INVALID_ARGUMENT", ex); }

    try { await client.GetLatestReadingAsync(new SensorRequest { SensorId = id, DelayMs = 1500 }, deadline: DateTime.UtcNow.AddMilliseconds(200)); }
    catch (RpcException ex) { PrintError("DEADLINE", ex); }

    using (var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(200)))
    {
        try { await client.GetLatestReadingAsync(new SensorRequest { SensorId = id, DelayMs = 10000 }, cancellationToken: cancel.Token); }
        catch (RpcException ex) { PrintError("CANCELLATION", ex); }
    }
}
catch (RpcException ex)
{
    PrintError("CONNECTION/RPC", ex);
    if (ex.StatusCode == StatusCode.Unavailable)
        Console.WriteLine("Start Sensor.Grpc server first, and check that HTTP/2 port 5278 is reachable.");
    Environment.ExitCode = 1;
}

static void PrintError(string label, RpcException ex) => Console.WriteLine($"{label}: code={ex.StatusCode}; detail={ex.Status.Detail}");

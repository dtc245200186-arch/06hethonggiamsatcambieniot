using System.Collections.Concurrent;
using Microsoft.AspNetCore.SignalR.Client;
using Shared.Contracts;

var hubUrl = args.Length > 0 ? args[0] : "http://localhost:5062/hubs/notifications";
using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
var watchedSensors = new ConcurrentDictionary<Guid, byte>();

await using var connection = new HubConnectionBuilder()
    .WithUrl(hubUrl)
    .WithAutomaticReconnect()
    .Build();

connection.On<string>("SystemNotice", message => Console.WriteLine($"\n[SYSTEM] {message}"));
connection.On<string>("DemoMessage", message => Console.WriteLine($"\n{message}"));
connection.On<SensorReadingProcessedEvent>("ReceiveReading", reading =>
    Console.WriteLine($"\n[READING] {reading.RecordedAt:O} {reading.SensorName} ({reading.SensorId}) = {reading.Value}; range [{reading.MinThreshold}, {reading.MaxThreshold}] status={reading.Severity}"));
connection.On<SensorAlertEvent>("ReceiveAlert", alert =>
    Console.WriteLine($"\n[ALERT/{alert.Severity}] {alert.SensorName} ({alert.SensorId}) at {alert.Location}: {alert.Message}"));

connection.Reconnecting += error =>
{
    Console.WriteLine($"\n[CONNECTION] Reconnecting: {error?.Message ?? "connection interrupted"}");
    return Task.CompletedTask;
};
connection.Reconnected += async newId =>
{
    Console.WriteLine($"\n[CONNECTION] Reconnected. New connectionId={newId ?? "(none)"}; restoring {watchedSensors.Count} sensor group(s).");
    foreach (var sensorId in watchedSensors.Keys)
        await connection.InvokeAsync("WatchSensor", sensorId, stop.Token);
};
connection.Closed += error =>
{
    if (!stop.IsCancellationRequested)
        _ = Task.Run(() => RetryConnectionAsync(connection, stop.Token));
    Console.WriteLine($"\n[CONNECTION] Closed: {error?.Message ?? "closed"}");
    return Task.CompletedTask;
};

await RetryConnectionAsync(connection, stop.Token);
Console.WriteLine($"Connected to {hubUrl}. connectionId={connection.ConnectionId}");
PrintHelp();

while (!stop.IsCancellationRequested)
{
    Console.Write("dashboard> ");
    var line = Console.ReadLine();
    if (line is null) break;
    var parts = line.Trim().Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
    if (parts.Length == 0) continue;

    try
    {
        switch (parts[0].ToLowerInvariant())
        {
            case "help": PrintHelp(); break;
            case "id": Console.WriteLine($"connectionId={connection.ConnectionId ?? "(disconnected)"}"); break;
            case "watch" when parts.Length >= 2 && Guid.TryParse(parts[1], out var sensorToWatch):
                await connection.InvokeAsync("WatchSensor", sensorToWatch, stop.Token);
                watchedSensors.TryAdd(sensorToWatch, 0);
                Console.WriteLine($"Watching sensor-{sensorToWatch:D}");
                break;
            case "unwatch" when parts.Length >= 2 && Guid.TryParse(parts[1], out var sensorToUnwatch):
                await connection.InvokeAsync("UnwatchSensor", sensorToUnwatch, stop.Token);
                watchedSensors.TryRemove(sensorToUnwatch, out _);
                Console.WriteLine($"Stopped watching sensor-{sensorToUnwatch:D}");
                break;
            case "direct" when parts.Length >= 3:
                await connection.InvokeAsync("SendDirect", parts[1], parts[2], stop.Token);
                break;
            case "broadcast" when parts.Length >= 2:
                await connection.InvokeAsync("SendBroadcast", line[(line.IndexOf(' ') + 1)..], stop.Token);
                break;
            case "group" when parts.Length >= 3 && Guid.TryParse(parts[1], out var groupSensor):
                await connection.InvokeAsync("SendSensorGroup", groupSensor, parts[2], stop.Token);
                break;
            case "quit": stop.Cancel(); break;
            default: Console.WriteLine("Invalid command. Type 'help'."); break;
        }
    }
    catch (Exception ex) { Console.WriteLine($"[COMMAND ERROR] {ex.Message}"); }
}

static async Task RetryConnectionAsync(HubConnection connection, CancellationToken ct)
{
    while (!ct.IsCancellationRequested && connection.State == HubConnectionState.Disconnected)
    {
        try
        {
            Console.WriteLine("[CONNECTION] Connecting...");
            await connection.StartAsync(ct);
            Console.WriteLine($"[CONNECTION] Connected. connectionId={connection.ConnectionId}");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        catch (Exception ex)
        {
            Console.WriteLine($"[CONNECTION] Initial/retry connection failed: {ex.Message}. Retry in 3 seconds.");
            await Task.Delay(TimeSpan.FromSeconds(3), ct);
        }
    }
}

static void PrintHelp()
{
    Console.WriteLine("Commands: watch <sensor-guid> | unwatch <sensor-guid> | id | direct <connectionId> <message> | broadcast <message> | group <sensor-guid> <message> | help | quit");
}

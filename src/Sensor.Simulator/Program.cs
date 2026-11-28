using System.Net.Http.Json;
using Shared.Contracts;

var apiUrl = args.ElementAtOrDefault(0) ?? "http://localhost:5277";
var sensorName = args.ElementAtOrDefault(1) ?? $"Temperature-{Environment.MachineName}-{Random.Shared.Next(100, 999)}";
var location = args.ElementAtOrDefault(2) ?? "Lab A";
using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
using var client = new HttpClient { BaseAddress = new Uri(apiUrl) };

var create = await client.PostAsJsonAsync("/sensors", new CreateSensorRequest(sensorName, "Temperature", location, 15, 35), stop.Token);
if (!create.IsSuccessStatusCode)
{
    Console.Error.WriteLine($"Sensor registration failed: {(int)create.StatusCode} {await create.Content.ReadAsStringAsync(stop.Token)}");
    return;
}

var sensor = await create.Content.ReadFromJsonAsync<SensorDto>(cancellationToken: stop.Token)
    ?? throw new InvalidOperationException("Sensor API returned an empty response.");
Console.WriteLine($"Registered {sensor.Name}; sensorId={sensor.Id}; location={sensor.Location}; thresholds=[{sensor.MinThreshold}, {sensor.MaxThreshold}]");
Console.WriteLine("Sending every 2 seconds. Values cycle through normal, Warning and Critical examples. Ctrl+C to stop.");

double[] values = [22.5, 27.0, 36.0, 42.5, 31.0, 12.0, 8.0];
var index = 0;
try
{
    while (!stop.IsCancellationRequested)
    {
        var value = values[index++ % values.Length];
        try
        {
            var response = await client.PostAsJsonAsync($"/sensors/{sensor.Id}/readings", new CreateReadingRequest(value, DateTime.UtcNow), stop.Token);
            Console.WriteLine($"{DateTime.UtcNow:O} value={value} -> {(int)response.StatusCode} {response.StatusCode}");
            if (!response.IsSuccessStatusCode)
                Console.WriteLine($"[API ERROR] {await response.Content.ReadAsStringAsync(stop.Token)}");
        }
        catch (HttpRequestException ex) { Console.WriteLine($"[API UNAVAILABLE] {ex.Message}; will retry with the next reading."); }
        await Task.Delay(TimeSpan.FromSeconds(2), stop.Token);
    }
}
catch (OperationCanceledException) when (stop.IsCancellationRequested) { }

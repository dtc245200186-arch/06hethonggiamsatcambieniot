using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Grpc.Core;

namespace Sensor.Grpc;

internal sealed record CreateSensorRequest(string Name, string Type, string Location, double MinThreshold, double MaxThreshold);
internal sealed record SensorDto(Guid Id, string Name, string Type, string Location, double MinThreshold, double MaxThreshold, DateTime CreatedAt);
internal sealed record CreateReadingRequest(double Value, DateTime? RecordedAt);
internal sealed record SensorReadingDto(Guid Id, Guid SensorId, double Value, DateTime RecordedAt, bool IsAlert, string? AlertMessage, string SensorName, double MinThreshold, double MaxThreshold, string Severity);

public sealed class SensorMonitoringService(IHttpClientFactory clients, ILogger<SensorMonitoringService> logger)
    : SensorMonitoring.SensorMonitoringBase
{
    private readonly HttpClient api = clients.CreateClient("SensorApi");

    public override async Task<SensorReply> RegisterSensor(RegisterSensorRequest request, ServerCallContext context)
    {
        if (string.IsNullOrWhiteSpace(request.Name) || string.IsNullOrWhiteSpace(request.Type) || string.IsNullOrWhiteSpace(request.Location))
            throw Invalid("Name, type and location are required.");
        if (!double.IsFinite(request.MinThreshold) || !double.IsFinite(request.MaxThreshold) || request.MinThreshold >= request.MaxThreshold)
            throw Invalid("Thresholds must be finite and minimum must be less than maximum.");
        var response = await api.PostAsJsonAsync("/sensors", new CreateSensorRequest(request.Name, request.Type, request.Location, request.MinThreshold, request.MaxThreshold), context.CancellationToken);
        await EnsureSuccess(response, context.CancellationToken);
        var sensor = await response.Content.ReadFromJsonAsync<SensorDto>(cancellationToken: context.CancellationToken)
            ?? throw new RpcException(new Status(StatusCode.Internal, "Sensor API returned an empty response."));
        return ToReply(sensor);
    }

    public override async Task<SubmitReadingReply> SubmitReading(SubmitReadingRequest request, ServerCallContext context)
    {
        var sensorId = ParseId(request.SensorId);
        if (!double.IsFinite(request.Value)) throw Invalid("value must be finite.");
        var sensor = await GetSensor(sensorId, context.CancellationToken);
        var recordedAt = ParseDate(request.RecordedAtUtc) ?? DateTime.UtcNow;
        var response = await api.PostAsJsonAsync($"/sensors/{sensorId}/readings", new CreateReadingRequest(request.Value, recordedAt), context.CancellationToken);
        await EnsureSuccess(response, context.CancellationToken);
        using var body = await response.Content.ReadFromJsonAsync<JsonDocument>(cancellationToken: context.CancellationToken)
            ?? throw new RpcException(new Status(StatusCode.Internal, "Sensor API returned an empty queue acknowledgement."));
        var correlationId = body.RootElement.GetProperty("correlationId").GetGuid();
        var (alert, severity) = Classify(request.Value, sensor.MinThreshold, sensor.MaxThreshold);
        logger.LogInformation("[gRPC] Queued reading {Value} for sensor {SensorId}, correlation {CorrelationId}", request.Value, sensorId, correlationId);
        return new SubmitReadingReply { CorrelationId = correlationId.ToString(), Status = "Queued", ExceedsThreshold = alert, Severity = severity, MinThreshold = sensor.MinThreshold, MaxThreshold = sensor.MaxThreshold };
    }

    public override async Task<ReadingReply> GetLatestReading(SensorRequest request, ServerCallContext context)
    {
        if (request.DelayMs < 0 || request.DelayMs > 30000) throw Invalid("delay_ms must be between 0 and 30000.");
        if (request.DelayMs > 0) await Task.Delay(request.DelayMs, context.CancellationToken);
        var id = ParseId(request.SensorId);
        var response = await api.GetAsync($"/sensors/{id}/readings/latest", context.CancellationToken);
        await EnsureSuccess(response, context.CancellationToken);
        var result = await response.Content.ReadFromJsonAsync<SensorReadingDto>(cancellationToken: context.CancellationToken)
            ?? throw new RpcException(new Status(StatusCode.Internal, "Sensor API returned an empty reading."));
        return ToReply(result);
    }

    public override async Task<ReadingHistoryReply> GetReadingHistory(HistoryRequest request, ServerCallContext context)
    {
        var id = ParseId(request.SensorId);
        var from = ParseDate(request.FromUtc);
        var to = ParseDate(request.ToUtc);
        if (from.HasValue && to.HasValue && from > to) throw Invalid("from_utc must be earlier than or equal to to_utc.");
        if (request.Limit < 0 || request.Limit > 500) throw Invalid("limit must be between 0 and 500.");
        var historyLimit = request.Limit == 0 ? 100 : request.Limit;
        var query = $"/sensors/{id}/readings?limit={historyLimit}";
        if (from.HasValue) query += $"&from={Uri.EscapeDataString(from.Value.ToString("O"))}";
        if (to.HasValue) query += $"&to={Uri.EscapeDataString(to.Value.ToString("O"))}";
        var response = await api.GetAsync(query, context.CancellationToken);
        await EnsureSuccess(response, context.CancellationToken);
        var rows = await response.Content.ReadFromJsonAsync<List<SensorReadingDto>>(cancellationToken: context.CancellationToken) ?? [];
        var reply = new ReadingHistoryReply();
        reply.Readings.AddRange(rows.Take(historyLimit).Select(ToReply));
        return reply;
    }

    public override async Task<ThresholdReply> CheckThreshold(CheckThresholdRequest request, ServerCallContext context)
    {
        var id = ParseId(request.SensorId);
        if (!double.IsFinite(request.Value)) throw Invalid("value must be finite.");
        var sensor = await GetSensor(id, context.CancellationToken);
        var (alert, severity) = Classify(request.Value, sensor.MinThreshold, sensor.MaxThreshold);
        return new ThresholdReply { ExceedsThreshold = alert, Severity = severity, MinThreshold = sensor.MinThreshold, MaxThreshold = sensor.MaxThreshold, Message = alert ? $"Value {request.Value} is outside [{sensor.MinThreshold}, {sensor.MaxThreshold}]." : "Reading is within the configured threshold." };
    }

    private async Task<SensorDto> GetSensor(Guid id, CancellationToken ct)
    {
        var response = await api.GetAsync($"/sensors/{id}", ct);
        await EnsureSuccess(response, ct);
        return await response.Content.ReadFromJsonAsync<SensorDto>(cancellationToken: ct)
            ?? throw new RpcException(new Status(StatusCode.Internal, "Sensor API returned an empty sensor."));
    }

    private static async Task EnsureSuccess(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode) return;
        if (response.StatusCode == HttpStatusCode.NotFound) throw new RpcException(new Status(StatusCode.NotFound, await response.Content.ReadAsStringAsync(ct)));
        if (response.StatusCode == HttpStatusCode.BadRequest) throw Invalid(await response.Content.ReadAsStringAsync(ct));
        throw new RpcException(new Status(StatusCode.Unavailable, $"Sensor API returned {(int)response.StatusCode}."));
    }
    private static RpcException Invalid(string message) => new(new Status(StatusCode.InvalidArgument, message));
    private static Guid ParseId(string value) => Guid.TryParse(value, out var id) ? id : throw Invalid("sensor_id must be a GUID.");
    private static DateTime? ParseDate(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (!DateTimeOffset.TryParse(value, out var parsed)) throw Invalid("Timestamp must be an ISO-8601 date-time.");
        return parsed.UtcDateTime;
    }
    private static (bool Alert, string Severity) Classify(double value, double min, double max)
    {
        if (value >= min && value <= max) return (false, "Normal");
        var overshoot = value < min ? min - value : value - max;
        return (true, overshoot >= (max - min) * .2 ? "Critical" : "Warning");
    }
    private static SensorReply ToReply(SensorDto s) => new() { Id = s.Id.ToString(), Name = s.Name, Type = s.Type, Location = s.Location, MinThreshold = s.MinThreshold, MaxThreshold = s.MaxThreshold, CreatedAtUtc = s.CreatedAt.ToUniversalTime().ToString("O") };
    private static ReadingReply ToReply(SensorReadingDto r) => new() { Id = r.Id.ToString(), SensorId = r.SensorId.ToString(), Value = r.Value, RecordedAtUtc = r.RecordedAt.ToUniversalTime().ToString("O"), IsAlert = r.IsAlert, AlertMessage = r.AlertMessage ?? "", SensorName = r.SensorName, MinThreshold = r.MinThreshold, MaxThreshold = r.MaxThreshold, Severity = r.Severity };
}

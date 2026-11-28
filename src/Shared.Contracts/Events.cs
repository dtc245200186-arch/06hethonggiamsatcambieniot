namespace Shared.Contracts;

// Message từ Sensor.Api -> RabbitMQ -> Monitor.Worker
public record SensorReadingReceivedEvent(
    Guid CorrelationId,
    Guid SensorId,
    double Value,
    DateTime RecordedAt
);

// Message from Monitor.Worker to Notification.Service for every persisted reading.
public record SensorReadingProcessedEvent(
    Guid CorrelationId,
    Guid SensorId,
    string SensorName,
    string Location,
    double Value,
    double MinThreshold,
    double MaxThreshold,
    DateTime RecordedAt,
    bool IsAlert,
    string? AlertMessage,
    string Severity
);

// Message từ Monitor.Worker -> RabbitMQ -> Notification.Service -> Dashboard.Client
public record SensorAlertEvent(
    Guid CorrelationId,
    Guid SensorId,
    string SensorName,
    string Location,
    double Value,
    double MinThreshold,
    double MaxThreshold,
    DateTime RecordedAt,
    string Message,
    string Severity
);

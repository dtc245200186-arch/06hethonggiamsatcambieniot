using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Monitor.Worker.Data;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Shared.Contracts;

namespace Monitor.Worker;

public sealed class Worker(
    ILogger<Worker> logger,
    IDbContextFactory<WorkerDbContext> dbFactory,
    IConfiguration configuration) : BackgroundService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ConsumeAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
            catch (Exception ex)
            {
                logger.LogError(ex, "RabbitMQ consumer stopped. Retrying in 3 seconds.");
                await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);
            }
        }
    }

    private async Task ConsumeAsync(CancellationToken ct)
    {
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
            await db.Database.EnsureCreatedAsync(ct);

        var factory = new ConnectionFactory
        {
            HostName = configuration["RabbitMQ:HostName"] ?? "localhost",
            Port = int.TryParse(configuration["RabbitMQ:Port"], out var port) ? port : 5672,
            UserName = configuration["RabbitMQ:UserName"] ?? "admin",
            Password = configuration["RabbitMQ:Password"] ?? "admin123",
            ConsumerDispatchConcurrency = 1
        };

        await using var connection = await factory.CreateConnectionAsync(ct);
        await using var consumerChannel = await connection.CreateChannelAsync(cancellationToken: ct);
        await using var publisherChannel = await connection.CreateChannelAsync(cancellationToken: ct);
        await consumerChannel.QueueDeclareAsync(QueueNames.SensorReadings, durable: true, exclusive: false, autoDelete: false, arguments: null, cancellationToken: ct);
        await publisherChannel.QueueDeclareAsync(QueueNames.SensorReadingsProcessed, durable: true, exclusive: false, autoDelete: false, arguments: null, cancellationToken: ct);
        await publisherChannel.QueueDeclareAsync(QueueNames.SensorAlerts, durable: true, exclusive: false, autoDelete: false, arguments: null, cancellationToken: ct);
        await consumerChannel.BasicQosAsync(0, 10, false, ct);

        var consumer = new AsyncEventingBasicConsumer(consumerChannel);
        consumer.ReceivedAsync += async (_, ea) =>
        {
            try
            {
                var evt = JsonSerializer.Deserialize<SensorReadingReceivedEvent>(ea.Body.Span, JsonOptions)
                    ?? throw new InvalidOperationException("Empty sensor reading message.");
                await ProcessAsync(evt, publisherChannel, ct);
                await consumerChannel.BasicAckAsync(ea.DeliveryTag, multiple: false, cancellationToken: ct);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed processing message {DeliveryTag}; returning it to queue.", ea.DeliveryTag);
                await consumerChannel.BasicNackAsync(ea.DeliveryTag, multiple: false, requeue: true, cancellationToken: ct);
            }
        };

        await consumerChannel.BasicConsumeAsync(QueueNames.SensorReadings, autoAck: false, consumer, ct);
        logger.LogInformation("Consuming {Queue} and persisting to SQLite.", QueueNames.SensorReadings);
        await Task.Delay(Timeout.Infinite, ct);
    }

    private async Task ProcessAsync(SensorReadingReceivedEvent evt, IChannel publisherChannel, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var sensor = await db.Sensors.AsNoTracking().SingleOrDefaultAsync(s => s.Id == evt.SensorId, ct);
        if (sensor is null)
        {
            logger.LogWarning("Dropping reading {CorrelationId}: sensor {SensorId} does not exist.", evt.CorrelationId, evt.SensorId);
            return;
        }

        var isAlert = evt.Value < sensor.MinThreshold || evt.Value > sensor.MaxThreshold;
        var exceededBy = evt.Value < sensor.MinThreshold ? sensor.MinThreshold - evt.Value : evt.Value - sensor.MaxThreshold;
        var range = sensor.MaxThreshold - sensor.MinThreshold;
        var severity = !isAlert ? "Normal" : exceededBy >= range * 0.2 ? "Critical" : "Warning";
        var message = !isAlert ? null : $"{sensor.Name} reading {evt.Value} is outside [{sensor.MinThreshold}, {sensor.MaxThreshold}].";

        // CorrelationId is the reading primary key, so redelivery does not duplicate persisted rows.
        var reading = await db.SensorReadings.FindAsync([evt.CorrelationId], ct);
        if (reading is null)
        {
            db.SensorReadings.Add(new WorkerSensorReadingEntity
            {
                Id = evt.CorrelationId, SensorId = sensor.Id, SensorName = sensor.Name, Value = evt.Value,
                RecordedAt = evt.RecordedAt, MinThreshold = sensor.MinThreshold, MaxThreshold = sensor.MaxThreshold,
                IsAlert = isAlert, AlertMessage = message, Severity = severity
            });
            await db.SaveChangesAsync(ct);
        }

        var processed = new SensorReadingProcessedEvent(evt.CorrelationId, sensor.Id, sensor.Name, sensor.Location,
            evt.Value, sensor.MinThreshold, sensor.MaxThreshold, evt.RecordedAt, isAlert, message, severity);
        await PublishAsync(publisherChannel, QueueNames.SensorReadingsProcessed, processed, ct);

        if (isAlert)
        {
            var alert = new SensorAlertEvent(evt.CorrelationId, sensor.Id, sensor.Name, sensor.Location, evt.Value,
                sensor.MinThreshold, sensor.MaxThreshold, evt.RecordedAt, message!, severity);
            await PublishAsync(publisherChannel, QueueNames.SensorAlerts, alert, ct);
        }

        logger.LogInformation("[{CorrelationId}] {SensorName}={Value} {Severity}", evt.CorrelationId, sensor.Name, evt.Value, severity);
    }

    private static async Task PublishAsync<T>(IChannel channel, string queue, T evt, CancellationToken ct)
    {
        var body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(evt, JsonOptions));
        var properties = new BasicProperties { Persistent = true };
        await channel.BasicPublishAsync(string.Empty, queue, mandatory: false, basicProperties: properties, body, ct);
    }
}

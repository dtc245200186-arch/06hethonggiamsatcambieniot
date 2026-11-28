using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR;
using Notification.Service;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Shared.Contracts;

namespace Notification.Service;

public sealed class NotificationConsumer(
    IHubContext<NotificationHub> hub,
    IConfiguration configuration,
    ILogger<NotificationConsumer> logger) : BackgroundService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await ConsumeAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
            catch (Exception ex)
            {
                logger.LogError(ex, "Notification RabbitMQ consumer disconnected; retrying in 3 seconds.");
                await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);
            }
        }
    }

    private async Task ConsumeAsync(CancellationToken ct)
    {
        var factory = new ConnectionFactory
        {
            HostName = configuration["RabbitMQ:HostName"] ?? "localhost",
            Port = int.TryParse(configuration["RabbitMQ:Port"], out var port) ? port : 5672,
            UserName = configuration["RabbitMQ:UserName"] ?? "admin",
            Password = configuration["RabbitMQ:Password"] ?? "admin123",
            ConsumerDispatchConcurrency = 1
        };

        await using var connection = await factory.CreateConnectionAsync(ct);
        await using var channel = await connection.CreateChannelAsync(cancellationToken: ct);
        await channel.QueueDeclareAsync(QueueNames.SensorReadingsProcessed, durable: true, exclusive: false, autoDelete: false, arguments: null, cancellationToken: ct);
        await channel.QueueDeclareAsync(QueueNames.SensorAlerts, durable: true, exclusive: false, autoDelete: false, arguments: null, cancellationToken: ct);
        await channel.BasicQosAsync(0, 10, false, ct);

        var consumer = new AsyncEventingBasicConsumer(channel);
        consumer.ReceivedAsync += async (_, ea) =>
        {
            try
            {
                if (ea.RoutingKey == QueueNames.SensorReadingsProcessed)
                {
                    var reading = JsonSerializer.Deserialize<SensorReadingProcessedEvent>(ea.Body.Span, JsonOptions)
                        ?? throw new InvalidOperationException("Empty processed reading event.");
                    await hub.Clients.All.SendAsync("ReceiveReading", reading, ct);
                }
                else
                {
                    var alert = JsonSerializer.Deserialize<SensorAlertEvent>(ea.Body.Span, JsonOptions)
                        ?? throw new InvalidOperationException("Empty sensor alert event.");
                    await hub.Clients.Group(NotificationHub.SensorGroup(alert.SensorId)).SendAsync("ReceiveAlert", alert, ct);
                }
                await channel.BasicAckAsync(ea.DeliveryTag, multiple: false, cancellationToken: ct);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed delivering notification {DeliveryTag}; returning to queue.", ea.DeliveryTag);
                await channel.BasicNackAsync(ea.DeliveryTag, multiple: false, requeue: true, cancellationToken: ct);
            }
        };

        await channel.BasicConsumeAsync(QueueNames.SensorReadingsProcessed, autoAck: false, consumer, ct);
        await channel.BasicConsumeAsync(QueueNames.SensorAlerts, autoAck: false, consumer, ct);
        logger.LogInformation("Listening for processed readings and sensor alerts.");
        await Task.Delay(Timeout.Infinite, ct);
    }
}

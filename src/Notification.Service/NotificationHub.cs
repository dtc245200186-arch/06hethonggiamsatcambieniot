using Microsoft.AspNetCore.SignalR;

namespace Notification.Service;

public sealed class NotificationHub(ILogger<NotificationHub> logger) : Hub
{
    public override async Task OnConnectedAsync()
    {
        logger.LogInformation("Dashboard connected: {ConnectionId}", Context.ConnectionId);
        await Clients.All.SendAsync("SystemNotice", $"Dashboard connected: {Context.ConnectionId}");
        await base.OnConnectedAsync();
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        logger.LogInformation(exception, "Dashboard disconnected: {ConnectionId}", Context.ConnectionId);
        await Clients.All.SendAsync("SystemNotice", $"Dashboard disconnected: {Context.ConnectionId}");
        await base.OnDisconnectedAsync(exception);
    }

    public async Task WatchSensor(Guid sensorId)
    {
        var group = SensorGroup(sensorId);
        await Groups.AddToGroupAsync(Context.ConnectionId, group);
        logger.LogInformation("{ConnectionId} joined {Group}", Context.ConnectionId, group);
        // Change 1: membership changes are visible to every connected dashboard.
        await Clients.All.SendAsync("SystemNotice", $"{Context.ConnectionId} joined {group}");
    }

    public async Task UnwatchSensor(Guid sensorId)
    {
        var group = SensorGroup(sensorId);
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, group);
        logger.LogInformation("{ConnectionId} left {Group}", Context.ConnectionId, group);
        await Clients.All.SendAsync("SystemNotice", $"{Context.ConnectionId} left {group}");
    }

    // Classroom demonstrations for the three SignalR delivery scopes.
    public Task SendDirect(string connectionId, string message) =>
        Clients.Client(connectionId).SendAsync("DemoMessage", $"[DIRECT from {Context.ConnectionId}] {message}");

    public Task SendBroadcast(string message) =>
        Clients.All.SendAsync("DemoMessage", $"[BROADCAST from {Context.ConnectionId}] {message}");

    public Task SendSensorGroup(Guid sensorId, string message) =>
        Clients.Group(SensorGroup(sensorId)).SendAsync("DemoMessage", $"[GROUP {sensorId} from {Context.ConnectionId}] {message}");

    public static string SensorGroup(Guid sensorId) => $"sensor-{sensorId:D}";
}

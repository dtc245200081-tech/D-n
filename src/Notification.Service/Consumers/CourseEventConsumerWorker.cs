using Microsoft.AspNetCore.SignalR;
using Notification.Service.Hubs;
using Shared.Contracts.Events;
using Shared.Contracts.Realtime;

namespace Notification.Service.Consumers;

public sealed class RabbitMqOptions
{
    public const string SectionName = "RabbitMQ";
    public string Host { get; set; } = "localhost";
    public int Port { get; set; } = 5672;
    public string User { get; set; } = "guest";
    public string Password { get; set; } = "guest";
    public string VirtualHost { get; set; } = "/";
    public string QueueName { get; set; } = RabbitMqTopology.NotificationQueue;
}

/// <summary>
/// Stage 2 consumer skeleton. Stage 4 wires RabbitMQ.Client subscription and manual ACK.
/// </summary>
public sealed class CourseEventConsumerWorker(
    IHubContext<CourseHub> hubContext,
    ILogger<CourseEventConsumerWorker> logger) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation(
            "Notification consumer skeleton initialized for queue {QueueName}. RabbitMQ wiring scheduled for Stage 4.",
            RabbitMqTopology.NotificationQueue);
        return Task.CompletedTask;
    }

    public Task BroadcastCourseUpdatedAsync(RegistrationEventEnvelope envelope, CancellationToken ct)
    {
        var message = new CourseUpdatedMessage(
            envelope.CourseId,
            envelope.EventType,
            envelope.RemainingSeats,
            envelope.CapacityVersion,
            envelope.OccurredAt);

        return hubContext.Clients
            .Group(SignalRContract.CourseGroup(envelope.CourseId))
            .SendAsync(SignalRContract.CourseUpdatedEvent, message, ct);
    }
}

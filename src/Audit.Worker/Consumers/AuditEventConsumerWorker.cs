using Shared.Contracts.Events;

namespace Audit.Worker.Consumers;

public sealed class RabbitMqOptions
{
    public const string SectionName = "RabbitMQ";
    public string Host { get; set; } = "localhost";
    public int Port { get; set; } = 5672;
    public string User { get; set; } = "guest";
    public string Password { get; set; } = "guest";
    public string VirtualHost { get; set; } = "/";
    public string QueueName { get; set; } = RabbitMqTopology.AuditQueue;
}

/// <summary>
/// Stage 2 consumer skeleton. Stage 4 wires RabbitMQ.Client subscription, idempotent DB insert, and manual ACK.
/// </summary>
public sealed class AuditEventConsumerWorker(ILogger<AuditEventConsumerWorker> logger) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation(
            "Audit consumer skeleton initialized for queue {QueueName}. RabbitMQ wiring scheduled for Stage 4.",
            RabbitMqTopology.AuditQueue);
        return Task.CompletedTask;
    }
}

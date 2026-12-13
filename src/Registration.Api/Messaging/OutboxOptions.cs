namespace Registration.Api.Messaging;

public sealed class CapacityServiceOptions
{
    public const string SectionName = "Services";
    public string CapacityGrpc { get; set; } = "http://localhost:8081";
    public int TimeoutSeconds { get; set; } = 5;
}

public sealed class OutboxOptions
{
    public const string SectionName = "Outbox";
    public int PollIntervalMs { get; set; } = 500;
    public int BatchSize { get; set; } = 20;
    public int MaxRetries { get; set; } = 10;
}

public sealed class RabbitMqOptions
{
    public const string SectionName = "RabbitMQ";
    public string Host { get; set; } = "localhost";
    public int Port { get; set; } = 5672;
    public string User { get; set; } = "guest";
    public string Password { get; set; } = "guest";
    public string VirtualHost { get; set; } = "/";
}

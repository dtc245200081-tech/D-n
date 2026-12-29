using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Audit.Worker.Persistence;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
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

public sealed class AuditEventConsumerWorker(
    IServiceScopeFactory scopeFactory,
    IOptions<RabbitMqOptions> options,
    ILogger<AuditEventConsumerWorker> logger) : BackgroundService
{
    private static readonly JsonSerializerOptions CamelCaseJson = new(JsonSerializerDefaults.Web);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var opts = options.Value;
        while (!stoppingToken.IsCancellationRequested)
        {
            IConnection? connection = null;
            IChannel? channel = null;

            try
            {
                var factory = new ConnectionFactory
                {
                    HostName = opts.Host,
                    Port = opts.Port,
                    UserName = opts.User,
                    Password = opts.Password,
                    VirtualHost = opts.VirtualHost,
                    AutomaticRecoveryEnabled = true
                };

                connection = await factory.CreateConnectionAsync(stoppingToken);
                channel = await connection.CreateChannelAsync(cancellationToken: stoppingToken);

                await channel.ExchangeDeclareAsync(
                    exchange: RabbitMqTopology.ExchangeName,
                    type: RabbitMqTopology.ExchangeType,
                    durable: true,
                    autoDelete: false,
                    cancellationToken: stoppingToken);

                await channel.QueueDeclareAsync(
                    queue: opts.QueueName,
                    durable: true,
                    exclusive: false,
                    autoDelete: false,
                    cancellationToken: stoppingToken);

                await channel.QueueBindAsync(opts.QueueName, RabbitMqTopology.ExchangeName, RabbitMqTopology.RoutingKeyCreated, cancellationToken: stoppingToken);
                await channel.QueueBindAsync(opts.QueueName, RabbitMqTopology.ExchangeName, RabbitMqTopology.RoutingKeyCancelled, cancellationToken: stoppingToken);
                await channel.BasicQosAsync(prefetchSize: 0, prefetchCount: 16, global: false, cancellationToken: stoppingToken);

                var channelClosedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                channel.ChannelShutdownAsync += (_, _) =>
                {
                    channelClosedTcs.TrySetResult();
                    return Task.CompletedTask;
                };

                var consumer = new AsyncEventingBasicConsumer(channel);
                consumer.ReceivedAsync += async (_, ea) =>
                {
                    try
                    {
                        await ProcessDeliveryAsync(ea.Body, stoppingToken);
                        await channel.BasicAckAsync(ea.DeliveryTag, multiple: false, cancellationToken: stoppingToken);
                    }
                    catch (JsonException ex)
                    {
                        logger.LogError(
                            ex,
                            "Service={ServiceName} Operation={Operation} ErrorCode={ErrorCode} QueueName={QueueName}",
                            "Audit.Worker", "ConsumeEvent", "INVALID_JSON", opts.QueueName);
                        await channel.BasicNackAsync(ea.DeliveryTag, multiple: false, requeue: false, cancellationToken: stoppingToken);
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                        // Shutdown requested; broker will requeue unacked deliveries.
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning(
                            ex,
                            "Service={ServiceName} Operation={Operation} ErrorCode={ErrorCode} QueueName={QueueName}",
                            "Audit.Worker", "ConsumeEvent", "PERSIST_RETRY", opts.QueueName);
                        try
                        {
                            await channel.BasicNackAsync(ea.DeliveryTag, multiple: false, requeue: true, cancellationToken: stoppingToken);
                        }
                        catch
                        {
                            // Channel already closed; broker will redeliver.
                        }
                    }
                };

                await channel.BasicConsumeAsync(
                    queue: opts.QueueName,
                    autoAck: false,
                    consumer: consumer,
                    cancellationToken: stoppingToken);

                logger.LogInformation("Audit consumer listening on queue {QueueName}.", opts.QueueName);

                using var reg = stoppingToken.Register(() => channelClosedTcs.TrySetResult());
                await channelClosedTcs.Task;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Audit consumer connection loop error for {QueueName}; reconnecting in 3s.", opts.QueueName);
            }
            finally
            {
                if (channel is not null)
                {
                    try { await channel.DisposeAsync(); } catch { /* ignore */ }
                }

                if (connection is not null)
                {
                    try { await connection.DisposeAsync(); } catch { /* ignore */ }
                }
            }

            if (!stoppingToken.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);
            }
        }
    }

    public async Task<bool> ProcessDeliveryAsync(ReadOnlyMemory<byte> body, CancellationToken ct)
    {
        var rawJson = Encoding.UTF8.GetString(body.Span);
        var envelope = JsonSerializer.Deserialize<RegistrationEventEnvelope>(rawJson, CamelCaseJson)
            ?? throw new JsonException("Deserialized RegistrationEventEnvelope was null.");

        var sw = Stopwatch.StartNew();
        using var scope = scopeFactory.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<IAuditRepository>();
        var recorded = await repository.TryRecordAuditAsync(envelope, rawJson, ct);
        sw.Stop();

        logger.LogInformation(
            "Service={ServiceName} Operation={Operation} CorrelationId={CorrelationId} RegistrationId={RegistrationId} CourseId={CourseId} EventId={EventId} Result={Result} DurationMs={DurationMs}",
            "Audit.Worker", "ConsumeEvent", envelope.CorrelationId, envelope.RegistrationId, envelope.CourseId, envelope.EventId,
            recorded ? "Recorded" : "DuplicateSkipped", sw.ElapsedMilliseconds);

        return recorded;
    }
}

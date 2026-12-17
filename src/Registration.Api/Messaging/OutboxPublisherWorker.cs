using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using Registration.Api.Application;
using Registration.Api.Domain;
using Shared.Contracts.Events;

namespace Registration.Api.Messaging;

public interface IRabbitMqEventPublisher
{
    Task PublishAsync(OutboxMessage message, CancellationToken ct);
}

public sealed class RabbitMqEventPublisher(IOptions<RabbitMqOptions> options)
    : IRabbitMqEventPublisher, IAsyncDisposable
{
    private readonly SemaphoreSlim _sync = new(1, 1);
    private IConnection? _connection;
    private IChannel? _channel;

    public async Task PublishAsync(OutboxMessage message, CancellationToken ct)
    {
        await _sync.WaitAsync(ct);
        try
        {
            var channel = await EnsureChannelAsync(ct);
            var properties = new BasicProperties
            {
                Persistent = true,
                ContentType = "application/json",
                MessageId = message.Id.ToString("D"),
                CorrelationId = message.CorrelationId,
                Type = message.EventType
            };

            var body = Encoding.UTF8.GetBytes(message.PayloadJson);
            await channel.BasicPublishAsync(
                exchange: RabbitMqTopology.ExchangeName,
                routingKey: message.RoutingKey,
                mandatory: false,
                basicProperties: properties,
                body: body,
                cancellationToken: ct);
        }
        catch
        {
            await ResetConnectionAsync();
            throw;
        }
        finally
        {
            _sync.Release();
        }
    }

    private async Task<IChannel> EnsureChannelAsync(CancellationToken ct)
    {
        if (_connection is { IsOpen: true } && _channel is { IsOpen: true })
        {
            return _channel;
        }

        await ResetConnectionAsync();

        var opts = options.Value;
        var factory = new ConnectionFactory
        {
            HostName = opts.Host,
            Port = opts.Port,
            UserName = opts.User,
            Password = opts.Password,
            VirtualHost = opts.VirtualHost,
            AutomaticRecoveryEnabled = true
        };

        _connection = await factory.CreateConnectionAsync(ct);
        var channelOptions = new CreateChannelOptions(
            publisherConfirmationsEnabled: true,
            publisherConfirmationTrackingEnabled: true);
        _channel = await _connection.CreateChannelAsync(channelOptions, ct);

        await _channel.ExchangeDeclareAsync(
            exchange: RabbitMqTopology.ExchangeName,
            type: RabbitMqTopology.ExchangeType,
            durable: true,
            autoDelete: false,
            cancellationToken: ct);

        return _channel;
    }

    private async Task ResetConnectionAsync()
    {
        if (_channel is not null)
        {
            try { await _channel.DisposeAsync(); } catch { /* ignore cleanup errors */ }
            _channel = null;
        }

        if (_connection is not null)
        {
            try { await _connection.DisposeAsync(); } catch { /* ignore cleanup errors */ }
            _connection = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await ResetConnectionAsync();
        _sync.Dispose();
    }
}

public sealed class OutboxPublisherWorker(
    IServiceScopeFactory scopeFactory,
    IRabbitMqEventPublisher publisher,
    IOptions<OutboxOptions> outboxOptions,
    ILogger<OutboxPublisherWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var opts = outboxOptions.Value;
        var pollDelay = TimeSpan.FromMilliseconds(Math.Max(100, opts.PollIntervalMs));

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var processedCount = await PublishPendingBatchAsync(stoppingToken);
                if (processedCount >= opts.BatchSize)
                {
                    continue;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "OutboxPublisherWorker poll cycle failed; retrying after delay.");
            }

            await Task.Delay(pollDelay, stoppingToken);
        }
    }

    public async Task<int> PublishPendingBatchAsync(CancellationToken ct)
    {
        var opts = outboxOptions.Value;
        using var scope = scopeFactory.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<IOutboxRepository>();

        var now = DateTimeOffset.UtcNow;
        var batch = await repository.ClaimReadyBatchAsync(Math.Max(1, opts.BatchSize), now, ct);
        if (batch.Count == 0)
        {
            return 0;
        }

        var publishedCount = 0;
        foreach (var message in batch)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                await publisher.PublishAsync(message, ct);
                await repository.MarkPublishedAsync(message.Id, DateTimeOffset.UtcNow, ct);
                sw.Stop();
                publishedCount++;

                logger.LogInformation(
                    "Service={ServiceName} Operation={Operation} CorrelationId={CorrelationId} EventId={EventId} RoutingKey={RoutingKey} Result={Result} DurationMs={DurationMs}",
                    "Registration.Api", "PublishEvent", message.CorrelationId, message.Id, message.RoutingKey, "Published", sw.ElapsedMilliseconds);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                sw.Stop();
                var nextRetryCount = message.RetryCount + 1;
                var backoffSeconds = nextRetryCount >= opts.MaxRetries
                    ? 300
                    : Math.Min(60, Math.Pow(2, Math.Min(6, nextRetryCount)));
                var nextRetryAt = DateTimeOffset.UtcNow.AddSeconds(backoffSeconds);

                await repository.MarkRetryFailedAsync(message.Id, nextRetryCount, nextRetryAt, ex.Message, ct);

                if (nextRetryCount >= opts.MaxRetries)
                {
                    logger.LogError(
                        ex,
                        "Service={ServiceName} Operation={Operation} CorrelationId={CorrelationId} EventId={EventId} RetryCount={RetryCount} Result={Result} DurationMs={DurationMs}",
                        "Registration.Api", "PublishEvent", message.CorrelationId, message.Id, nextRetryCount, "MaxRetriesExceeded", sw.ElapsedMilliseconds);
                }
                else
                {
                    logger.LogWarning(
                        ex,
                        "Service={ServiceName} Operation={Operation} CorrelationId={CorrelationId} EventId={EventId} RetryCount={RetryCount} NextRetryAt={NextRetryAt} Result={Result} DurationMs={DurationMs}",
                        "Registration.Api", "PublishEvent", message.CorrelationId, message.Id, nextRetryCount, nextRetryAt, "RetryScheduled", sw.ElapsedMilliseconds);
                }
            }
        }

        return publishedCount;
    }
}

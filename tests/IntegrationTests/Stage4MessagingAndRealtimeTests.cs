using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Audit.Worker.Consumers;
using Audit.Worker.Persistence;
using CourseCapacity.Contracts;
using CourseCapacity.Service.Grpc;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Notification.Service.Consumers;
using Notification.Service.Hubs;
using Registration.Api.Application;
using Registration.Api.Domain;
using Registration.Api.Messaging;
using Shared.Contracts.Events;
using Shared.Contracts.Realtime;
using Xunit;
using NotificationRabbitOptions = Notification.Service.Consumers.RabbitMqOptions;

namespace IntegrationTests;

public sealed class Stage4MessagingAndRealtimeTests
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task OutboxPublisher_RetriesWithBackoffOnFailure_AndMarksPublishedOnlyAfterConfirm()
    {
        var store = new InMemoryRegistrationAndOutboxStore();
        var broker = new InMemoryRabbitMqBroker { FailNextPublish = true };

        var eventId = Guid.NewGuid();
        var envelope = new RegistrationEventEnvelope(
            eventId, RegistrationEventTypes.RegistrationCreated, 1, DateTimeOffset.UtcNow,
            "corr-outbox-1", Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 18, 13);

        store.SeedOutbox(new OutboxMessage
        {
            Id = eventId,
            EventType = envelope.EventType,
            RoutingKey = RabbitMqTopology.RoutingKeyCreated,
            CorrelationId = envelope.CorrelationId,
            PayloadJson = JsonSerializer.Serialize(envelope, JsonOpts),
            CreatedAt = DateTimeOffset.UtcNow
        });

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IOutboxRepository>(store);
        await using var sp = services.BuildServiceProvider();

        var worker = new OutboxPublisherWorker(
            sp.GetRequiredService<IServiceScopeFactory>(),
            broker,
            Options.Create(new OutboxOptions { BatchSize = 10, MaxRetries = 5, PollIntervalMs = 100 }),
            sp.GetRequiredService<ILogger<OutboxPublisherWorker>>());

        // Pass 1: broker down -> not published, retry count incremented, backoff scheduled
        var published1 = await worker.PublishPendingBatchAsync(CancellationToken.None);
        Assert.Equal(0, published1);
        Assert.Empty(broker.PublishedMessages);

        var msgAfterFail = store.OutboxSnapshot.Single();
        Assert.Null(msgAfterFail.PublishedAt);
        Assert.Equal(1, msgAfterFail.RetryCount);
        Assert.NotNull(msgAfterFail.NextRetryAt);

        // Fast-forward nextRetryAt to simulate backoff elapsed & broker recovery
        msgAfterFail.NextRetryAt = DateTimeOffset.UtcNow.AddSeconds(-1);
        broker.FailNextPublish = false;

        // Pass 2: broker up -> published & marked PublishedAt
        var published2 = await worker.PublishPendingBatchAsync(CancellationToken.None);
        Assert.Equal(1, published2);
        Assert.Single(broker.PublishedMessages);
        Assert.NotNull(store.OutboxSnapshot.Single().PublishedAt);
    }

    [Fact]
    public async Task TC09_AuditConsumer_DeduplicatesRepeatedEventId_AndRejectsMalformedJson()
    {
        var auditRepo = new InMemoryAuditRepository();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IAuditRepository>(auditRepo);
        await using var sp = services.BuildServiceProvider();

        var consumer = new AuditEventConsumerWorker(
            sp.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new Audit.Worker.Consumers.RabbitMqOptions()),
            sp.GetRequiredService<ILogger<AuditEventConsumerWorker>>());

        var envelope = new RegistrationEventEnvelope(
            Guid.NewGuid(), RegistrationEventTypes.RegistrationCreated, 1, DateTimeOffset.UtcNow,
            "corr-audit-1", Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 18, 13);
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(envelope, JsonOpts));

        // First delivery records audit log
        Assert.True(await consumer.ProcessDeliveryAsync(bytes, CancellationToken.None));
        Assert.Single(auditRepo.Logs);
        Assert.Equal("corr-audit-1", auditRepo.Logs[0].CorrelationId);

        // Duplicate delivery with same EventId is skipped idempotently
        Assert.False(await consumer.ProcessDeliveryAsync(bytes, CancellationToken.None));
        Assert.Single(auditRepo.Logs);

        // Malformed JSON throws JsonException so RabbitMQ consumer NACKs without requeue
        var invalidBytes = Encoding.UTF8.GetBytes("{not-valid-json");
        await Assert.ThrowsAsync<JsonException>(() => consumer.ProcessDeliveryAsync(invalidBytes, CancellationToken.None));
    }

    [Fact]
    public async Task TC10_NotificationService_BroadcastsRealtimeCourseUpdateToMultipleSubscribedClients()
    {
        var courseId = Guid.Parse("22222222-2222-4222-8222-222222222223");
        var capacityRepo = new InMemoryCourseCapacityRepository();

        // Boot Capacity gRPC + Notification SignalR Hub in-memory
        using var capacityFactory = new WebApplicationFactory<CourseCapacityGrpcService>()
            .WithWebHostBuilder(builder =>
            {
                builder.ConfigureTestServices(services =>
                {
                    services.RemoveAll<CourseCapacity.Service.Persistence.ICourseCapacityRepository>();
                    services.AddSingleton<CourseCapacity.Service.Persistence.ICourseCapacityRepository>(capacityRepo);
                });
            });

        using var notificationFactory = new WebApplicationFactory<CourseHub>()
            .WithWebHostBuilder(builder =>
            {
                builder.ConfigureTestServices(services =>
                {
                    services.Configure<NotificationRabbitOptions>(o => o.Enabled = false);
                    services.AddGrpcClient<CourseCapacity.Contracts.CourseCapacity.CourseCapacityClient>(o =>
                    {
                        o.Address = new Uri("http://localhost");
                    }).ConfigurePrimaryHttpMessageHandler(() =>
                        new TestServerGrpcHandler(capacityFactory.Server.CreateHandler()));
                });
            });

        var client1Received = new ConcurrentQueue<CourseUpdatedMessage>();
        var client2Received = new ConcurrentQueue<CourseUpdatedMessage>();
        var bothReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        void Track(ConcurrentQueue<CourseUpdatedMessage> q, CourseUpdatedMessage msg)
        {
            q.Enqueue(msg);
            if (!client1Received.IsEmpty && !client2Received.IsEmpty)
            {
                bothReceived.TrySetResult();
            }
        }

        await using var hubConn1 = BuildTestHubConnection(notificationFactory);
        await using var hubConn2 = BuildTestHubConnection(notificationFactory);

        hubConn1.On<CourseUpdatedMessage>(SignalRContract.CourseUpdatedEvent, m => Track(client1Received, m));
        hubConn2.On<CourseUpdatedMessage>(SignalRContract.CourseUpdatedEvent, m => Track(client2Received, m));

        await hubConn1.StartAsync();
        await hubConn2.StartAsync();

        await hubConn1.InvokeAsync("SubscribeCourse", courseId.ToString("D"));
        await hubConn2.InvokeAsync("SubscribeCourse", courseId.ToString("D"));

        // Deliver RabbitMQ event payload to Notification consumer
        var consumer = notificationFactory.Services
            .GetServices<Microsoft.Extensions.Hosting.IHostedService>()
            .OfType<CourseEventConsumerWorker>()
            .Single();

        var envelope = new RegistrationEventEnvelope(
            Guid.NewGuid(),
            RegistrationEventTypes.RegistrationCreated,
            1,
            DateTimeOffset.UtcNow,
            "corr-signalr-1",
            Guid.NewGuid(),
            Guid.NewGuid(),
            courseId,
            RemainingSeats: 0,
            CapacityVersion: 10);

        var body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(envelope, JsonOpts));
        await consumer.ProcessDeliveryAsync(body, CancellationToken.None);

        var completed = await Task.WhenAny(bothReceived.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(bothReceived.Task, completed);

        Assert.True(client1Received.TryDequeue(out var msg1));
        Assert.True(client2Received.TryDequeue(out var msg2));
        Assert.Equal(courseId, msg1!.CourseId);
        Assert.Equal(0, msg1.RemainingSeats);
        Assert.Equal(10, msg1.CapacityVersion);
        Assert.Equal(10, msg2!.CapacityVersion);
    }

    private static HubConnection BuildTestHubConnection(WebApplicationFactory<CourseHub> factory) =>
        new HubConnectionBuilder()
            .WithUrl($"http://localhost{SignalRContract.HubEndpoint}", opts =>
            {
                opts.HttpMessageHandlerFactory = _ => factory.Server.CreateHandler();
            })
            .Build();

    private sealed class TestServerGrpcHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var response = await base.SendAsync(request, ct);
            response.Version = request.Version;
            return response;
        }
    }
}

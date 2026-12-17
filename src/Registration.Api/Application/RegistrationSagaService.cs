using System.Diagnostics;
using System.Text.Json;
using Registration.Api.Domain;
using Shared.Contracts.Events;

namespace Registration.Api.Application;

public enum ReserveOutcomeKind
{
    Confirmed,
    CourseFull,
    CourseNotFound,
    Rejected
}

public sealed record ReserveOutcome(
    ReserveOutcomeKind Kind,
    string ResultCode,
    int RemainingSeats,
    long CapacityVersion);

public sealed record CancelOutcome(
    bool Succeeded,
    string ResultCode,
    int RemainingSeats,
    long CapacityVersion);

public interface IRegistrationSagaService
{
    Task<ReserveOutcome> ReserveAndCompleteAsync(Domain.Registration registration, string correlationId, CancellationToken ct);
    Task<CancelOutcome> ReleaseAndCompleteAsync(Domain.Registration registration, string correlationId, CancellationToken ct);
}

public sealed class RegistrationSagaService(
    IRegistrationRepository repository,
    ICapacityGrpcClient capacityClient,
    ILogger<RegistrationSagaService> logger) : IRegistrationSagaService
{
    private static readonly JsonSerializerOptions CamelCaseJson = new(JsonSerializerDefaults.Web);

    public async Task<ReserveOutcome> ReserveAndCompleteAsync(
        Domain.Registration registration,
        string correlationId,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var grpcResponse = await capacityClient.ReserveSeatAsync(
            registration.Id,
            registration.CourseId,
            correlationId,
            ct);
        sw.Stop();

        var now = DateTimeOffset.UtcNow;

        if (string.Equals(grpcResponse.ResultCode, CapacityResultCodes.Ok, StringComparison.Ordinal))
        {
            var outbox = BuildOutboxMessage(
                eventType: RegistrationEventTypes.RegistrationCreated,
                routingKey: RabbitMqTopology.RoutingKeyCreated,
                correlationId: correlationId,
                registration: registration,
                remainingSeats: grpcResponse.RemainingSeats,
                capacityVersion: grpcResponse.CapacityVersion,
                occurredAt: now);

            await repository.MarkConfirmedWithOutboxAsync(registration.Id, outbox, now, ct);

            logger.LogInformation(
                "Service={ServiceName} Operation={Operation} CorrelationId={CorrelationId} RegistrationId={RegistrationId} CourseId={CourseId} Result={Result} DurationMs={DurationMs}",
                "Registration.Api", "ConfirmRegistration", correlationId, registration.Id, registration.CourseId, "Confirmed", sw.ElapsedMilliseconds);

            return new ReserveOutcome(
                ReserveOutcomeKind.Confirmed,
                CapacityResultCodes.Ok,
                grpcResponse.RemainingSeats,
                grpcResponse.CapacityVersion);
        }

        await repository.MarkRejectedAsync(registration.Id, now, ct);

        var kind = grpcResponse.ResultCode switch
        {
            CapacityResultCodes.CourseFull => ReserveOutcomeKind.CourseFull,
            CapacityResultCodes.CourseNotFound => ReserveOutcomeKind.CourseNotFound,
            _ => ReserveOutcomeKind.Rejected
        };

        logger.LogWarning(
            "Service={ServiceName} Operation={Operation} CorrelationId={CorrelationId} RegistrationId={RegistrationId} CourseId={CourseId} Result={Result} DurationMs={DurationMs}",
            "Registration.Api", "RejectRegistration", correlationId, registration.Id, registration.CourseId, grpcResponse.ResultCode, sw.ElapsedMilliseconds);

        return new ReserveOutcome(
            kind,
            grpcResponse.ResultCode,
            grpcResponse.RemainingSeats,
            grpcResponse.CapacityVersion);
    }

    public async Task<CancelOutcome> ReleaseAndCompleteAsync(
        Domain.Registration registration,
        string correlationId,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var grpcResponse = await capacityClient.ReleaseSeatAsync(
            registration.Id,
            registration.CourseId,
            correlationId,
            ct);
        sw.Stop();

        var now = DateTimeOffset.UtcNow;

        if (string.Equals(grpcResponse.ResultCode, CapacityResultCodes.Ok, StringComparison.Ordinal) ||
            string.Equals(grpcResponse.ResultCode, CapacityResultCodes.AlreadyReleased, StringComparison.Ordinal))
        {
            var outbox = BuildOutboxMessage(
                eventType: RegistrationEventTypes.RegistrationCancelled,
                routingKey: RabbitMqTopology.RoutingKeyCancelled,
                correlationId: correlationId,
                registration: registration,
                remainingSeats: grpcResponse.RemainingSeats,
                capacityVersion: grpcResponse.CapacityVersion,
                occurredAt: now);

            await repository.MarkCancelledWithOutboxAsync(registration.Id, outbox, now, ct);

            logger.LogInformation(
                "Service={ServiceName} Operation={Operation} CorrelationId={CorrelationId} RegistrationId={RegistrationId} CourseId={CourseId} Result={Result} DurationMs={DurationMs}",
                "Registration.Api", "CancelRegistration", correlationId, registration.Id, registration.CourseId, grpcResponse.ResultCode, sw.ElapsedMilliseconds);

            return new CancelOutcome(
                true,
                grpcResponse.ResultCode,
                grpcResponse.RemainingSeats,
                grpcResponse.CapacityVersion);
        }

        logger.LogError(
            "Service={ServiceName} Operation={Operation} CorrelationId={CorrelationId} RegistrationId={RegistrationId} CourseId={CourseId} Result={Result} DurationMs={DurationMs}",
            "Registration.Api", "CancelRegistration", correlationId, registration.Id, registration.CourseId, grpcResponse.ResultCode, sw.ElapsedMilliseconds);

        return new CancelOutcome(
            false,
            grpcResponse.ResultCode,
            grpcResponse.RemainingSeats,
            grpcResponse.CapacityVersion);
    }

    private static OutboxMessage BuildOutboxMessage(
        string eventType,
        string routingKey,
        string correlationId,
        Domain.Registration registration,
        int remainingSeats,
        long capacityVersion,
        DateTimeOffset occurredAt)
    {
        var eventId = Guid.NewGuid();
        var envelope = new RegistrationEventEnvelope(
            EventId: eventId,
            EventType: eventType,
            SchemaVersion: 1,
            OccurredAt: occurredAt,
            CorrelationId: correlationId,
            RegistrationId: registration.Id,
            StudentId: registration.StudentId,
            CourseId: registration.CourseId,
            RemainingSeats: remainingSeats,
            CapacityVersion: capacityVersion);

        var payloadJson = JsonSerializer.Serialize(envelope, CamelCaseJson);
        return new OutboxMessage
        {
            Id = eventId,
            EventType = eventType,
            RoutingKey = routingKey,
            CorrelationId = correlationId,
            PayloadJson = payloadJson,
            CreatedAt = occurredAt,
            RetryCount = 0
        };
    }
}

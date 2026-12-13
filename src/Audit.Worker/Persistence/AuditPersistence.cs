using Shared.Contracts.Events;

namespace Audit.Worker.Persistence;

public sealed record ProcessedEvent(Guid EventId, DateTimeOffset ProcessedAt);

public sealed record AuditLog(
    Guid Id,
    Guid EventId,
    string EventType,
    string CorrelationId,
    Guid RegistrationId,
    Guid StudentId,
    Guid CourseId,
    DateTimeOffset OccurredAt,
    string PayloadJson);

public interface IAuditRepository
{
    /// <summary>
    /// Atomically checks ProcessedEvents and inserts AuditLog inside one transaction.
    /// Returns false if EventId was already processed (idempotent skip).
    /// </summary>
    Task<bool> TryRecordAuditAsync(RegistrationEventEnvelope envelope, string rawPayloadJson, CancellationToken ct);
}

public sealed class UnimplementedAuditRepository : IAuditRepository
{
    public Task<bool> TryRecordAuditAsync(RegistrationEventEnvelope envelope, string rawPayloadJson, CancellationToken ct) =>
        throw new NotImplementedException("Stage 4 pending: PostgreSQL AuditRepository not wired yet.");
}

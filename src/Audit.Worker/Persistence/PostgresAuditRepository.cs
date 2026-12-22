using System.Data;
using Npgsql;
using Shared.Contracts.Events;

namespace Audit.Worker.Persistence;

public sealed class PostgresAuditRepository(NpgsqlDataSource dataSource) : IAuditRepository
{
    public async Task<bool> TryRecordAuditAsync(
        RegistrationEventEnvelope envelope,
        string rawPayloadJson,
        CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);

        const string insertProcessedSql = """
            INSERT INTO processed_events (event_id)
            VALUES (@eventId)
            ON CONFLICT (event_id) DO NOTHING;
            """;

        int inserted;
        await using (var processedCmd = new NpgsqlCommand(insertProcessedSql, conn, tx))
        {
            processedCmd.Parameters.AddWithValue("eventId", envelope.EventId);
            inserted = await processedCmd.ExecuteNonQueryAsync(ct);
        }

        if (inserted == 0)
        {
            await tx.CommitAsync(ct);
            return false;
        }

        const string insertAuditSql = """
            INSERT INTO audit_logs (
                id, event_id, event_type, correlation_id,
                registration_id, student_id, course_id, occurred_at, payload)
            VALUES (
                @id, @eventId, @eventType, @correlationId,
                @registrationId, @studentId, @courseId, @occurredAt, @payload::jsonb);
            """;

        await using (var auditCmd = new NpgsqlCommand(insertAuditSql, conn, tx))
        {
            auditCmd.Parameters.AddWithValue("id", Guid.NewGuid());
            auditCmd.Parameters.AddWithValue("eventId", envelope.EventId);
            auditCmd.Parameters.AddWithValue("eventType", envelope.EventType);
            auditCmd.Parameters.AddWithValue("correlationId", envelope.CorrelationId);
            auditCmd.Parameters.AddWithValue("registrationId", envelope.RegistrationId);
            auditCmd.Parameters.AddWithValue("studentId", envelope.StudentId);
            auditCmd.Parameters.AddWithValue("courseId", envelope.CourseId);
            auditCmd.Parameters.AddWithValue("occurredAt", envelope.OccurredAt);
            auditCmd.Parameters.AddWithValue("payload", rawPayloadJson);
            await auditCmd.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
        return true;
    }
}

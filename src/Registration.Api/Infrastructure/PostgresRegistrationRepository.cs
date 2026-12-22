using System.Data;
using Npgsql;
using NpgsqlTypes;
using Registration.Api.Application;
using Registration.Api.Domain;

namespace Registration.Api.Infrastructure;

public sealed class PostgresRegistrationRepository(NpgsqlDataSource dataSource) : IRegistrationRepository
{
    public async Task<bool> StudentExistsAsync(Guid studentId, CancellationToken ct)
    {
        const string sql = "SELECT 1 FROM students WHERE id = @studentId;";
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("studentId", studentId);
        var result = await cmd.ExecuteScalarAsync(ct);
        return result is not null;
    }

    public async Task<Domain.Registration?> GetByIdAsync(Guid registrationId, CancellationToken ct)
    {
        const string sql = """
            SELECT id, student_id, course_id, status, idempotency_key, created_at, updated_at
            FROM registrations
            WHERE id = @id;
            """;

        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("id", registrationId);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? MapRegistration(reader) : null;
    }

    public async Task<Domain.Registration?> GetByIdempotencyKeyAsync(
        Guid studentId,
        string idempotencyKey,
        CancellationToken ct)
    {
        const string sql = """
            SELECT id, student_id, course_id, status, idempotency_key, created_at, updated_at
            FROM registrations
            WHERE student_id = @studentId AND idempotency_key = @idempotencyKey;
            """;

        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("studentId", studentId);
        cmd.Parameters.AddWithValue("idempotencyKey", idempotencyKey);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? MapRegistration(reader) : null;
    }

    public async Task<IReadOnlyList<Domain.Registration>> ListByStudentAsync(
        Guid studentId,
        bool includeAllStatuses,
        CancellationToken ct)
    {
        var sql = includeAllStatuses
            ? """
              SELECT id, student_id, course_id, status, idempotency_key, created_at, updated_at
              FROM registrations
              WHERE student_id = @studentId
              ORDER BY created_at DESC;
              """
            : """
              SELECT id, student_id, course_id, status, idempotency_key, created_at, updated_at
              FROM registrations
              WHERE student_id = @studentId AND status = 'Confirmed'
              ORDER BY created_at DESC;
              """;

        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("studentId", studentId);

        var items = new List<Domain.Registration>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            items.Add(MapRegistration(reader));
        }

        return items;
    }

    public async Task<IReadOnlyList<Domain.Registration>> GetStuckRegistrationsAsync(
        DateTimeOffset updatedBefore,
        int batchSize,
        CancellationToken ct)
    {
        const string sql = """
            SELECT id, student_id, course_id, status, idempotency_key, created_at, updated_at
            FROM registrations
            WHERE status IN ('Pending', 'Cancelling') AND updated_at < @updatedBefore
            ORDER BY updated_at ASC
            LIMIT @batchSize;
            """;

        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("updatedBefore", updatedBefore);
        cmd.Parameters.AddWithValue("batchSize", batchSize);

        var items = new List<Domain.Registration>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            items.Add(MapRegistration(reader));
        }

        return items;
    }

    public async Task<Domain.Registration> CreatePendingAsync(Domain.Registration registration, CancellationToken ct)
    {
        const string sql = """
            INSERT INTO registrations (id, student_id, course_id, status, idempotency_key, created_at, updated_at)
            VALUES (@id, @studentId, @courseId, @status, @idempotencyKey, @createdAt, @updatedAt);
            """;

        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("id", registration.Id);
        cmd.Parameters.AddWithValue("studentId", registration.StudentId);
        cmd.Parameters.AddWithValue("courseId", registration.CourseId);
        cmd.Parameters.AddWithValue("status", registration.Status.ToString());
        cmd.Parameters.Add(new NpgsqlParameter("idempotencyKey", NpgsqlDbType.Varchar)
        {
            Value = (object?)registration.IdempotencyKey ?? DBNull.Value
        });
        cmd.Parameters.AddWithValue("createdAt", registration.CreatedAt);
        cmd.Parameters.AddWithValue("updatedAt", registration.UpdatedAt);

        try
        {
            await cmd.ExecuteNonQueryAsync(ct);
            return registration;
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            if (string.Equals(ex.ConstraintName, "uq_registrations_idempotency_key", StringComparison.Ordinal) &&
                registration.IdempotencyKey is not null)
            {
                throw new DuplicateIdempotencyKeyException(registration.StudentId, registration.IdempotencyKey, ex);
            }

            if (string.Equals(ex.ConstraintName, "uq_registrations_active_student_course", StringComparison.Ordinal))
            {
                throw new DuplicateActiveRegistrationException(registration.StudentId, registration.CourseId, ex);
            }

            throw;
        }
    }

    public async Task MarkConfirmedWithOutboxAsync(
        Guid registrationId,
        OutboxMessage outbox,
        DateTimeOffset now,
        CancellationToken ct)
    {
        await UpdateStatusWithOutboxAsync(
            registrationId,
            expectedCurrentStatus: RegistrationStatus.Pending,
            targetStatus: RegistrationStatus.Confirmed,
            outbox,
            now,
            ct);
    }

    public async Task MarkRejectedAsync(Guid registrationId, DateTimeOffset now, CancellationToken ct)
    {
        const string sql = """
            UPDATE registrations
            SET status = 'Rejected',
                updated_at = @now
            WHERE id = @id AND status = 'Pending';
            """;

        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("id", registrationId);
        cmd.Parameters.AddWithValue("now", now);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<bool> TryBeginCancelAsync(Guid registrationId, DateTimeOffset now, CancellationToken ct)
    {
        const string sql = """
            UPDATE registrations
            SET status = 'Cancelling',
                updated_at = @now
            WHERE id = @id AND status = 'Confirmed';
            """;

        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("id", registrationId);
        cmd.Parameters.AddWithValue("now", now);
        var rows = await cmd.ExecuteNonQueryAsync(ct);
        return rows == 1;
    }

    public async Task MarkCancelledWithOutboxAsync(
        Guid registrationId,
        OutboxMessage outbox,
        DateTimeOffset now,
        CancellationToken ct)
    {
        await UpdateStatusWithOutboxAsync(
            registrationId,
            expectedCurrentStatus: RegistrationStatus.Cancelling,
            targetStatus: RegistrationStatus.Cancelled,
            outbox,
            now,
            ct);
    }

    private async Task UpdateStatusWithOutboxAsync(
        Guid registrationId,
        RegistrationStatus expectedCurrentStatus,
        RegistrationStatus targetStatus,
        OutboxMessage outbox,
        DateTimeOffset now,
        CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);

        const string updateSql = """
            UPDATE registrations
            SET status = @targetStatus,
                updated_at = @now
            WHERE id = @id AND status = @expectedStatus;
            """;

        int rows;
        await using (var updateCmd = new NpgsqlCommand(updateSql, conn, tx))
        {
            updateCmd.Parameters.AddWithValue("id", registrationId);
            updateCmd.Parameters.AddWithValue("targetStatus", targetStatus.ToString());
            updateCmd.Parameters.AddWithValue("expectedStatus", expectedCurrentStatus.ToString());
            updateCmd.Parameters.AddWithValue("now", now);
            rows = await updateCmd.ExecuteNonQueryAsync(ct);
        }

        // Only enqueue outbox event when this transaction actually performed the transition.
        if (rows == 1)
        {
            const string insertOutboxSql = """
                INSERT INTO outbox_messages (id, event_type, routing_key, correlation_id, payload, created_at, retry_count)
                VALUES (@id, @eventType, @routingKey, @correlationId, @payload::jsonb, @createdAt, @retryCount);
                """;

            await using var outboxCmd = new NpgsqlCommand(insertOutboxSql, conn, tx);
            outboxCmd.Parameters.AddWithValue("id", outbox.Id);
            outboxCmd.Parameters.AddWithValue("eventType", outbox.EventType);
            outboxCmd.Parameters.AddWithValue("routingKey", outbox.RoutingKey);
            outboxCmd.Parameters.AddWithValue("correlationId", outbox.CorrelationId);
            outboxCmd.Parameters.AddWithValue("payload", outbox.PayloadJson);
            outboxCmd.Parameters.AddWithValue("createdAt", outbox.CreatedAt);
            outboxCmd.Parameters.AddWithValue("retryCount", outbox.RetryCount);
            await outboxCmd.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
    }

    private static Domain.Registration MapRegistration(NpgsqlDataReader reader) =>
        Domain.Registration.Rehydrate(
            id: reader.GetGuid(0),
            studentId: reader.GetGuid(1),
            courseId: reader.GetGuid(2),
            status: Enum.Parse<RegistrationStatus>(reader.GetString(3), ignoreCase: false),
            idempotencyKey: reader.IsDBNull(4) ? null : reader.GetString(4),
            createdAt: reader.GetFieldValue<DateTimeOffset>(5),
            updatedAt: reader.GetFieldValue<DateTimeOffset>(6));
}

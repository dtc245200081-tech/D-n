using System.Data;
using Npgsql;
using Registration.Api.Application;
using Registration.Api.Domain;

namespace Registration.Api.Messaging;

public sealed class PostgresOutboxRepository(NpgsqlDataSource dataSource) : IOutboxRepository
{
    public async Task<IReadOnlyList<OutboxMessage>> ClaimReadyBatchAsync(
        int batchSize,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var leaseUntil = now.AddSeconds(30);

        const string sql = """
            WITH claimed AS (
                SELECT id
                FROM outbox_messages
                WHERE published_at IS NULL
                  AND (next_retry_at IS NULL OR next_retry_at <= @now)
                ORDER BY created_at ASC
                LIMIT @batchSize
                FOR UPDATE SKIP LOCKED
            )
            UPDATE outbox_messages m
            SET next_retry_at = @leaseUntil
            FROM claimed
            WHERE m.id = claimed.id
            RETURNING
                m.id,
                m.event_type,
                m.routing_key,
                m.correlation_id,
                m.payload::text,
                m.created_at,
                m.published_at,
                m.retry_count,
                m.next_retry_at,
                m.last_error;
            """;

        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await using var cmd = new NpgsqlCommand(sql, conn, tx);
        cmd.Parameters.AddWithValue("now", now);
        cmd.Parameters.AddWithValue("batchSize", batchSize);
        cmd.Parameters.AddWithValue("leaseUntil", leaseUntil);

        var items = new List<OutboxMessage>();
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                items.Add(new OutboxMessage
                {
                    Id = reader.GetGuid(0),
                    EventType = reader.GetString(1),
                    RoutingKey = reader.GetString(2),
                    CorrelationId = reader.GetString(3),
                    PayloadJson = reader.GetString(4),
                    CreatedAt = reader.GetFieldValue<DateTimeOffset>(5),
                    PublishedAt = reader.IsDBNull(6) ? null : reader.GetFieldValue<DateTimeOffset>(6),
                    RetryCount = reader.GetInt32(7),
                    NextRetryAt = reader.IsDBNull(8) ? null : reader.GetFieldValue<DateTimeOffset>(8),
                    LastError = reader.IsDBNull(9) ? null : reader.GetString(9)
                });
            }
        }

        await tx.CommitAsync(ct);
        items.Sort((a, b) => a.CreatedAt.CompareTo(b.CreatedAt));
        return items;
    }

    public async Task MarkPublishedAsync(Guid outboxId, DateTimeOffset publishedAt, CancellationToken ct)
    {
        const string sql = """
            UPDATE outbox_messages
            SET published_at = @publishedAt,
                next_retry_at = NULL,
                last_error = NULL
            WHERE id = @outboxId;
            """;

        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("outboxId", outboxId);
        cmd.Parameters.AddWithValue("publishedAt", publishedAt);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task MarkRetryFailedAsync(
        Guid outboxId,
        int nextRetryCount,
        DateTimeOffset nextRetryAt,
        string error,
        CancellationToken ct)
    {
        const string sql = """
            UPDATE outbox_messages
            SET retry_count = @nextRetryCount,
                next_retry_at = @nextRetryAt,
                last_error = @error
            WHERE id = @outboxId;
            """;

        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("outboxId", outboxId);
        cmd.Parameters.AddWithValue("nextRetryCount", nextRetryCount);
        cmd.Parameters.AddWithValue("nextRetryAt", nextRetryAt);
        cmd.Parameters.AddWithValue("error", error.Length > 2000 ? error[..2000] : error);
        await cmd.ExecuteNonQueryAsync(ct);
    }
}

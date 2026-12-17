using System.Data;
using CourseCapacity.Contracts;
using Npgsql;
using Shared.Contracts.Events;

namespace CourseCapacity.Service.Persistence;

public sealed class PostgresCourseCapacityRepository(
    NpgsqlDataSource dataSource,
    ILogger<PostgresCourseCapacityRepository> logger) : ICourseCapacityRepository
{
    public async Task<(IReadOnlyList<Domain.Course> Items, int TotalCount)> ListCoursesAsync(
        int page,
        int pageSize,
        CancellationToken ct)
    {
        var offset = (page - 1) * pageSize;

        await using var conn = await dataSource.OpenConnectionAsync(ct);

        await using var countCmd = new NpgsqlCommand("SELECT COUNT(*)::int FROM courses;", conn);
        var totalObj = await countCmd.ExecuteScalarAsync(ct);
        var totalCount = totalObj is int count ? count : Convert.ToInt32(totalObj);

        const string sql = """
            SELECT id, course_code, course_name, capacity, registered_count, version
            FROM courses
            ORDER BY course_code
            LIMIT @pageSize OFFSET @offset;
            """;

        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("pageSize", pageSize);
        cmd.Parameters.AddWithValue("offset", offset);

        var items = new List<Domain.Course>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            items.Add(MapCourse(reader));
        }

        return (items, totalCount);
    }

    public async Task<Domain.Course?> GetCourseAsync(Guid courseId, CancellationToken ct)
    {
        const string sql = """
            SELECT id, course_code, course_name, capacity, registered_count, version
            FROM courses
            WHERE id = @courseId;
            """;

        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("courseId", courseId);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? MapCourse(reader) : null;
    }

    public async Task<SeatOperationResponse> ReserveSeatAsync(
        Guid registrationId,
        Guid courseId,
        CancellationToken ct)
    {
        // Retry once if two concurrent callers race on the exact same brand-new registrationId PK.
        for (var attempt = 0; attempt < 2; attempt++)
        {
            await using var conn = await dataSource.OpenConnectionAsync(ct);
            await using var tx = await conn.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);

            var existing = await GetReservationForUpdateAsync(conn, tx, registrationId, ct);
            if (existing is not null)
            {
                var response = await HandleExistingReservationOnReserveAsync(conn, tx, existing.Value, courseId, ct);
                await tx.RollbackAsync(ct);
                return response;
            }

            const string reserveSql = """
                UPDATE courses
                SET registered_count = registered_count + 1,
                    version = version + 1
                WHERE id = @courseId AND registered_count < capacity
                RETURNING capacity - registered_count AS remaining_seats, version;
                """;

            int remainingSeats;
            long version;
            await using (var updateCmd = new NpgsqlCommand(reserveSql, conn, tx))
            {
                updateCmd.Parameters.AddWithValue("courseId", courseId);
                await using var reader = await updateCmd.ExecuteReaderAsync(ct);
                if (!await reader.ReadAsync(ct))
                {
                    await reader.CloseAsync();
                    var courseState = await GetCourseSeatStateAsync(conn, tx, courseId, ct);
                    await tx.RollbackAsync(ct);

                    if (courseState is null)
                    {
                        return new SeatOperationResponse
                        {
                            Success = false,
                            ResultCode = CapacityResultCodes.CourseNotFound,
                            RemainingSeats = 0,
                            CapacityVersion = 0
                        };
                    }

                    return new SeatOperationResponse
                    {
                        Success = false,
                        ResultCode = CapacityResultCodes.CourseFull,
                        RemainingSeats = courseState.Value.RemainingSeats,
                        CapacityVersion = courseState.Value.Version
                    };
                }

                remainingSeats = reader.GetInt32(0);
                version = reader.GetInt64(1);
            }

            const string insertReservationSql = """
                INSERT INTO course_reservations (registration_id, course_id, status)
                VALUES (@registrationId, @courseId, 'Reserved');
                """;

            try
            {
                await using var insertCmd = new NpgsqlCommand(insertReservationSql, conn, tx);
                insertCmd.Parameters.AddWithValue("registrationId", registrationId);
                insertCmd.Parameters.AddWithValue("courseId", courseId);
                await insertCmd.ExecuteNonQueryAsync(ct);
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation && attempt == 0)
            {
                logger.LogWarning(
                    "Concurrent ReserveSeat detected for RegistrationId={RegistrationId}; rolling back and reading committed reservation.",
                    registrationId);
                await tx.RollbackAsync(ct);
                continue;
            }

            await tx.CommitAsync(ct);
            return new SeatOperationResponse
            {
                Success = true,
                ResultCode = CapacityResultCodes.Ok,
                RemainingSeats = remainingSeats,
                CapacityVersion = version
            };
        }

        throw new InvalidOperationException($"Failed to resolve concurrent ReserveSeat for registration {registrationId:D}.");
    }

    public async Task<SeatOperationResponse> ReleaseSeatAsync(
        Guid registrationId,
        Guid courseId,
        CancellationToken ct)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);

        var existing = await GetReservationForUpdateAsync(conn, tx, registrationId, ct);
        if (existing is null)
        {
            await tx.RollbackAsync(ct);
            return new SeatOperationResponse
            {
                Success = false,
                ResultCode = CapacityResultCodes.ReservationNotFound,
                RemainingSeats = 0,
                CapacityVersion = 0
            };
        }

        if (existing.Value.CourseId != courseId)
        {
            await tx.RollbackAsync(ct);
            return new SeatOperationResponse
            {
                Success = false,
                ResultCode = CapacityResultCodes.RegistrationCourseMismatch,
                RemainingSeats = 0,
                CapacityVersion = 0
            };
        }

        if (string.Equals(existing.Value.Status, "Released", StringComparison.Ordinal))
        {
            var current = await GetCourseSeatStateAsync(conn, tx, courseId, ct);
            await tx.RollbackAsync(ct);
            return new SeatOperationResponse
            {
                Success = true,
                ResultCode = CapacityResultCodes.AlreadyReleased,
                RemainingSeats = current?.RemainingSeats ?? 0,
                CapacityVersion = current?.Version ?? 0
            };
        }

        const string updateReservationSql = """
            UPDATE course_reservations
            SET status = 'Released',
                released_at = NOW()
            WHERE registration_id = @registrationId AND status = 'Reserved';
            """;

        await using (var resCmd = new NpgsqlCommand(updateReservationSql, conn, tx))
        {
            resCmd.Parameters.AddWithValue("registrationId", registrationId);
            await resCmd.ExecuteNonQueryAsync(ct);
        }

        const string releaseSeatSql = """
            UPDATE courses
            SET registered_count = registered_count - 1,
                version = version + 1
            WHERE id = @courseId AND registered_count > 0
            RETURNING capacity - registered_count AS remaining_seats, version;
            """;

        int remainingSeats;
        long version;
        await using (var courseCmd = new NpgsqlCommand(releaseSeatSql, conn, tx))
        {
            courseCmd.Parameters.AddWithValue("courseId", courseId);
            await using var reader = await courseCmd.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct))
            {
                await reader.CloseAsync();
                await tx.RollbackAsync(ct);
                throw new InvalidOperationException(
                    $"Course '{courseId:D}' could not decrement registered_count during ReleaseSeat for '{registrationId:D}'.");
            }

            remainingSeats = reader.GetInt32(0);
            version = reader.GetInt64(1);
        }

        await tx.CommitAsync(ct);
        return new SeatOperationResponse
        {
            Success = true,
            ResultCode = CapacityResultCodes.Ok,
            RemainingSeats = remainingSeats,
            CapacityVersion = version
        };
    }

    private static async Task<SeatOperationResponse> HandleExistingReservationOnReserveAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        (Guid CourseId, string Status) existing,
        Guid requestedCourseId,
        CancellationToken ct)
    {
        if (existing.CourseId != requestedCourseId)
        {
            return new SeatOperationResponse
            {
                Success = false,
                ResultCode = CapacityResultCodes.RegistrationCourseMismatch,
                RemainingSeats = 0,
                CapacityVersion = 0
            };
        }

        var current = await GetCourseSeatStateAsync(conn, tx, requestedCourseId, ct);
        if (string.Equals(existing.Status, "Reserved", StringComparison.Ordinal))
        {
            return new SeatOperationResponse
            {
                Success = true,
                ResultCode = CapacityResultCodes.Ok,
                RemainingSeats = current?.RemainingSeats ?? 0,
                CapacityVersion = current?.Version ?? 0
            };
        }

        return new SeatOperationResponse
        {
            Success = false,
            ResultCode = CapacityResultCodes.AlreadyReleased,
            RemainingSeats = current?.RemainingSeats ?? 0,
            CapacityVersion = current?.Version ?? 0
        };
    }

    private static async Task<(Guid CourseId, string Status)?> GetReservationForUpdateAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        Guid registrationId,
        CancellationToken ct)
    {
        const string sql = """
            SELECT course_id, status
            FROM course_reservations
            WHERE registration_id = @registrationId
            FOR UPDATE;
            """;

        await using var cmd = new NpgsqlCommand(sql, conn, tx);
        cmd.Parameters.AddWithValue("registrationId", registrationId);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return null;
        }

        return (reader.GetGuid(0), reader.GetString(1));
    }

    private static async Task<(int RemainingSeats, long Version)?> GetCourseSeatStateAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        Guid courseId,
        CancellationToken ct)
    {
        const string sql = """
            SELECT capacity - registered_count AS remaining_seats, version
            FROM courses
            WHERE id = @courseId;
            """;

        await using var cmd = new NpgsqlCommand(sql, conn, tx);
        cmd.Parameters.AddWithValue("courseId", courseId);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return null;
        }

        return (reader.GetInt32(0), reader.GetInt64(1));
    }

    private static Domain.Course MapCourse(NpgsqlDataReader reader) =>
        new(
            id: reader.GetGuid(0),
            courseCode: reader.GetString(1),
            courseName: reader.GetString(2),
            capacity: reader.GetInt32(3),
            registeredCount: reader.GetInt32(4),
            version: reader.GetInt64(5));
}

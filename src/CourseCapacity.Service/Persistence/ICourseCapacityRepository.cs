using CourseCapacity.Contracts;

namespace CourseCapacity.Service.Persistence;

public interface ICourseCapacityRepository
{
    Task<(IReadOnlyList<Domain.Course> Items, int TotalCount)> ListCoursesAsync(int page, int pageSize, CancellationToken ct);
    Task<Domain.Course?> GetCourseAsync(Guid courseId, CancellationToken ct);

    /// <summary>
    /// Stage 3 requirement: must execute inside a short single DB transaction using atomic conditional UPDATE
    /// (WHERE id = @courseId AND registered_count &lt; capacity) and idempotent course_reservations check.
    /// </summary>
    Task<SeatOperationResponse> ReserveSeatAsync(Guid registrationId, Guid courseId, CancellationToken ct);

    /// <summary>
    /// Stage 3 requirement: must execute inside a short single DB transaction, decrementing registered_count
    /// only when existing reservation is Reserved, and returning ALREADY_RELEASED idempotently otherwise.
    /// </summary>
    Task<SeatOperationResponse> ReleaseSeatAsync(Guid registrationId, Guid courseId, CancellationToken ct);
}

public sealed class CapacityDatabaseOptions
{
    public const string SectionName = "ConnectionStrings";
    public string Capacity { get; set; } = string.Empty;
}

/// <summary>
/// Stage 2 skeleton placeholder to be replaced with PostgreSQL transactional repository in Stage 3.
/// </summary>
public sealed class UnimplementedCourseCapacityRepository : ICourseCapacityRepository
{
    public Task<(IReadOnlyList<Domain.Course> Items, int TotalCount)> ListCoursesAsync(int page, int pageSize, CancellationToken ct) =>
        throw new NotImplementedException("Stage 3 pending: PostgreSQL CourseCapacityRepository not wired yet.");

    public Task<Domain.Course?> GetCourseAsync(Guid courseId, CancellationToken ct) =>
        throw new NotImplementedException("Stage 3 pending: PostgreSQL CourseCapacityRepository not wired yet.");

    public Task<SeatOperationResponse> ReserveSeatAsync(Guid registrationId, Guid courseId, CancellationToken ct) =>
        throw new NotImplementedException("Stage 3 pending: PostgreSQL atomic ReserveSeat not wired yet.");

    public Task<SeatOperationResponse> ReleaseSeatAsync(Guid registrationId, Guid courseId, CancellationToken ct) =>
        throw new NotImplementedException("Stage 3 pending: PostgreSQL atomic ReleaseSeat not wired yet.");
}

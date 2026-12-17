using Registration.Api.Domain;

namespace Registration.Api.Application;

public sealed record CourseDto(
    Guid Id,
    string CourseCode,
    string CourseName,
    int Capacity,
    int RegisteredCount,
    int RemainingSeats,
    long CapacityVersion);

public sealed record PagedCoursesResponse(
    IReadOnlyList<CourseDto> Items,
    int Page,
    int PageSize,
    int TotalCount);

public sealed record CreateRegistrationRequest(Guid StudentId, Guid CourseId);

public sealed record CreateRegistrationResponse(
    Guid RegistrationId,
    string Status,
    Guid CourseId,
    int RemainingSeats,
    long CapacityVersion);

public sealed record CancelRegistrationResponse(
    Guid RegistrationId,
    string Status,
    int RemainingSeats,
    long CapacityVersion);

public sealed record StudentRegistrationItemDto(
    Guid RegistrationId,
    Guid CourseId,
    string CourseCode,
    string CourseName,
    string Status,
    DateTimeOffset CreatedAt);

public sealed record StudentRegistrationsResponse(
    Guid StudentId,
    IReadOnlyList<StudentRegistrationItemDto> Items);

public interface IRegistrationRepository
{
    Task<bool> StudentExistsAsync(Guid studentId, CancellationToken ct);
    Task<Domain.Registration?> GetByIdAsync(Guid registrationId, CancellationToken ct);
    Task<Domain.Registration?> GetByIdempotencyKeyAsync(Guid studentId, string idempotencyKey, CancellationToken ct);
    Task<IReadOnlyList<Domain.Registration>> ListByStudentAsync(Guid studentId, bool includeAllStatuses, CancellationToken ct);
    Task<IReadOnlyList<Domain.Registration>> GetStuckRegistrationsAsync(DateTimeOffset updatedBefore, int batchSize, CancellationToken ct);
    Task<Domain.Registration> CreatePendingAsync(Domain.Registration registration, CancellationToken ct);
    Task MarkConfirmedWithOutboxAsync(Guid registrationId, OutboxMessage outbox, DateTimeOffset now, CancellationToken ct);
    Task MarkRejectedAsync(Guid registrationId, DateTimeOffset now, CancellationToken ct);
    Task<bool> TryBeginCancelAsync(Guid registrationId, DateTimeOffset now, CancellationToken ct);
    Task MarkCancelledWithOutboxAsync(Guid registrationId, OutboxMessage outbox, DateTimeOffset now, CancellationToken ct);
}

public sealed class DuplicateActiveRegistrationException(Guid studentId, Guid courseId, Exception inner)
    : Exception($"Student '{studentId:D}' already has an active or pending registration for course '{courseId:D}'.", inner);

public sealed class DuplicateIdempotencyKeyException(Guid studentId, string idempotencyKey, Exception inner)
    : Exception($"Idempotency-Key '{idempotencyKey}' already exists for student '{studentId:D}'.", inner);

public interface IOutboxRepository
{
    /// <summary>
    /// Stage 4 requirement: claims unpublished rows using SELECT ... FOR UPDATE SKIP LOCKED
    /// so horizontal replicas of Registration.Api never double-publish the same outbox message.
    /// </summary>
    Task<IReadOnlyList<OutboxMessage>> ClaimReadyBatchAsync(int batchSize, DateTimeOffset now, CancellationToken ct);
    Task MarkPublishedAsync(Guid outboxId, DateTimeOffset publishedAt, CancellationToken ct);
    Task MarkRetryFailedAsync(Guid outboxId, int nextRetryCount, DateTimeOffset nextRetryAt, string error, CancellationToken ct);
}

public interface ICapacityGrpcClient
{
    Task<PagedCoursesResponse> ListCoursesAsync(int page, int pageSize, string correlationId, CancellationToken ct);
    Task<CourseDto?> GetCourseAsync(Guid courseId, string correlationId, CancellationToken ct);
    Task<CourseCapacity.Contracts.SeatOperationResponse> ReserveSeatAsync(Guid registrationId, Guid courseId, string correlationId, CancellationToken ct);
    Task<CourseCapacity.Contracts.SeatOperationResponse> ReleaseSeatAsync(Guid registrationId, Guid courseId, string correlationId, CancellationToken ct);
}

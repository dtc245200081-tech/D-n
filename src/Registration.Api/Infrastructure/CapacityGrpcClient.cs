using CourseCapacity.Contracts;
using Grpc.Core;
using Microsoft.Extensions.Options;
using Registration.Api.Application;
using Registration.Api.Messaging;
using Shared.Contracts.Observability;

namespace Registration.Api.Infrastructure;

public sealed class CapacityGrpcClient(
    CourseCapacity.Contracts.CourseCapacity.CourseCapacityClient client,
    IOptions<CapacityServiceOptions> options) : ICapacityGrpcClient
{
    private readonly TimeSpan _timeout = TimeSpan.FromSeconds(Math.Max(1, options.Value.TimeoutSeconds));

    public async Task<PagedCoursesResponse> ListCoursesAsync(int page, int pageSize, string correlationId, CancellationToken ct)
    {
        var response = await client.ListCoursesAsync(
            new ListCoursesRequest { Page = page, PageSize = pageSize },
            CreateHeaders(correlationId),
            DateTime.UtcNow.Add(_timeout),
            ct);

        var items = response.Courses.Select(MapCourse).ToList();
        return new PagedCoursesResponse(items, page, pageSize, response.TotalCount);
    }

    public async Task<CourseDto?> GetCourseAsync(Guid courseId, string correlationId, CancellationToken ct)
    {
        var response = await client.GetCourseAsync(
            new GetCourseRequest { CourseId = courseId.ToString("D") },
            CreateHeaders(correlationId),
            DateTime.UtcNow.Add(_timeout),
            ct);

        return response.Course is null ? null : MapCourse(response.Course);
    }

    public async Task<SeatOperationResponse> ReserveSeatAsync(Guid registrationId, Guid courseId, string correlationId, CancellationToken ct) =>
        await client.ReserveSeatAsync(
            new ReserveSeatRequest { RegistrationId = registrationId.ToString("D"), CourseId = courseId.ToString("D") },
            CreateHeaders(correlationId),
            DateTime.UtcNow.Add(_timeout),
            ct);

    public async Task<SeatOperationResponse> ReleaseSeatAsync(Guid registrationId, Guid courseId, string correlationId, CancellationToken ct) =>
        await client.ReleaseSeatAsync(
            new ReleaseSeatRequest { RegistrationId = registrationId.ToString("D"), CourseId = courseId.ToString("D") },
            CreateHeaders(correlationId),
            DateTime.UtcNow.Add(_timeout),
            ct);

    private static Metadata CreateHeaders(string correlationId) => new()
    {
        { CorrelationConstants.GrpcMetadataKey, correlationId }
    };

    private static CourseDto MapCourse(Course c) => new(
        Guid.Parse(c.Id),
        c.CourseCode,
        c.CourseName,
        c.Capacity,
        c.RegisteredCount,
        c.RemainingSeats,
        c.CapacityVersion);
}

/// <summary>
/// Stage 2 skeleton placeholder to be replaced with PostgreSQL repository in Stage 3.
/// </summary>
public sealed class UnimplementedRegistrationRepository : IRegistrationRepository
{
    public Task<bool> StudentExistsAsync(Guid studentId, CancellationToken ct) =>
        throw new NotImplementedException("Stage 3 pending: PostgreSQL RegistrationRepository not wired yet.");

    public Task<Domain.Registration?> GetByIdAsync(Guid registrationId, CancellationToken ct) =>
        throw new NotImplementedException("Stage 3 pending: PostgreSQL RegistrationRepository not wired yet.");

    public Task<Domain.Registration?> GetByIdempotencyKeyAsync(Guid studentId, string idempotencyKey, CancellationToken ct) =>
        throw new NotImplementedException("Stage 3 pending: PostgreSQL RegistrationRepository not wired yet.");

    public Task<IReadOnlyList<Domain.Registration>> ListByStudentAsync(Guid studentId, bool includeAllStatuses, CancellationToken ct) =>
        throw new NotImplementedException("Stage 3 pending: PostgreSQL RegistrationRepository not wired yet.");

    public Task<IReadOnlyList<Domain.Registration>> GetStuckRegistrationsAsync(DateTimeOffset updatedBefore, int batchSize, CancellationToken ct) =>
        throw new NotImplementedException("Stage 3 pending: PostgreSQL RegistrationRepository not wired yet.");

    public Task<Domain.Registration> CreatePendingAsync(Domain.Registration registration, CancellationToken ct) =>
        throw new NotImplementedException("Stage 3 pending: PostgreSQL RegistrationRepository not wired yet.");

    public Task MarkConfirmedWithOutboxAsync(Guid registrationId, Domain.OutboxMessage outbox, DateTimeOffset now, CancellationToken ct) =>
        throw new NotImplementedException("Stage 3 pending: PostgreSQL RegistrationRepository not wired yet.");

    public Task MarkRejectedAsync(Guid registrationId, DateTimeOffset now, CancellationToken ct) =>
        throw new NotImplementedException("Stage 3 pending: PostgreSQL RegistrationRepository not wired yet.");

    public Task<bool> TryBeginCancelAsync(Guid registrationId, DateTimeOffset now, CancellationToken ct) =>
        throw new NotImplementedException("Stage 3 pending: PostgreSQL RegistrationRepository not wired yet.");

    public Task MarkCancelledWithOutboxAsync(Guid registrationId, Domain.OutboxMessage outbox, DateTimeOffset now, CancellationToken ct) =>
        throw new NotImplementedException("Stage 3 pending: PostgreSQL RegistrationRepository not wired yet.");
}

/// <summary>
/// Stage 2 skeleton placeholder to be replaced with PostgreSQL Outbox repository (FOR UPDATE SKIP LOCKED) in Stage 4.
/// </summary>
public sealed class UnimplementedOutboxRepository : IOutboxRepository
{
    public Task<IReadOnlyList<Domain.OutboxMessage>> ClaimReadyBatchAsync(int batchSize, DateTimeOffset now, CancellationToken ct) =>
        throw new NotImplementedException("Stage 4 pending: PostgreSQL OutboxRepository not wired yet.");

    public Task MarkPublishedAsync(Guid outboxId, DateTimeOffset publishedAt, CancellationToken ct) =>
        throw new NotImplementedException("Stage 4 pending: PostgreSQL OutboxRepository not wired yet.");

    public Task MarkRetryFailedAsync(Guid outboxId, int nextRetryCount, DateTimeOffset nextRetryAt, string error, CancellationToken ct) =>
        throw new NotImplementedException("Stage 4 pending: PostgreSQL OutboxRepository not wired yet.");
}

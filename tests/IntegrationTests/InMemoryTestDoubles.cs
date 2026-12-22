using System.Collections.Concurrent;
using System.Text.Json;
using Audit.Worker.Persistence;
using CourseCapacity.Contracts;
using CourseCapacity.Service.Domain;
using CourseCapacity.Service.Persistence;
using Registration.Api.Application;
using Registration.Api.Domain;
using Registration.Api.Messaging;
using Shared.Contracts.Events;
using CourseDomain = CourseCapacity.Service.Domain.Course;
using RegDomain = Registration.Api.Domain.Registration;

namespace IntegrationTests;

/// <summary>
/// Thread-safe in-memory repositories enforcing the exact PostgreSQL constraints,
/// row-level locking invariants, and idempotency semantics for Stage 3 & 4 tests.
/// </summary>
internal sealed class InMemoryCourseCapacityRepository : ICourseCapacityRepository
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, CourseDomain> _courses = new();
    private readonly Dictionary<Guid, CourseReservation> _reservations = new();

    public InMemoryCourseCapacityRepository()
    {
        Seed(new CourseDomain(Guid.Parse("22222222-2222-4222-8222-222222222221"), "IT401", "Phat trien ung dung phan tan", 40, 21, 12));
        Seed(new CourseDomain(Guid.Parse("22222222-2222-4222-8222-222222222222"), "IT402", "Kien truc Microservices", 30, 30, 30));
        Seed(new CourseDomain(Guid.Parse("22222222-2222-4222-8222-222222222223"), "IT403", "He thong tranh cho cuoi (Concurrency Lab)", 10, 9, 9));
    }

    public void Seed(CourseDomain course)
    {
        lock (_gate)
        {
            _courses[course.Id] = course;
        }
    }

    public Task<(IReadOnlyList<CourseDomain> Items, int TotalCount)> ListCoursesAsync(int page, int pageSize, CancellationToken ct)
    {
        lock (_gate)
        {
            var ordered = _courses.Values.OrderBy(c => c.CourseCode, StringComparer.Ordinal).ToList();
            var items = ordered.Skip((page - 1) * pageSize).Take(pageSize).ToList();
            return Task.FromResult<(IReadOnlyList<CourseDomain>, int)>((items, ordered.Count));
        }
    }

    public Task<CourseDomain?> GetCourseAsync(Guid courseId, CancellationToken ct)
    {
        lock (_gate)
        {
            _courses.TryGetValue(courseId, out var course);
            return Task.FromResult(course);
        }
    }

    public Task<SeatOperationResponse> ReserveSeatAsync(Guid registrationId, Guid courseId, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_reservations.TryGetValue(registrationId, out var existing))
            {
                if (existing.CourseId != courseId)
                {
                    return Task.FromResult(new SeatOperationResponse
                    {
                        Success = false,
                        ResultCode = CapacityResultCodes.RegistrationCourseMismatch
                    });
                }

                _courses.TryGetValue(courseId, out var existingCourse);
                if (existing.Status == ReservationStatus.Reserved)
                {
                    return Task.FromResult(new SeatOperationResponse
                    {
                        Success = true,
                        ResultCode = CapacityResultCodes.Ok,
                        RemainingSeats = existingCourse?.RemainingSeats ?? 0,
                        CapacityVersion = existingCourse?.Version ?? 0
                    });
                }

                return Task.FromResult(new SeatOperationResponse
                {
                    Success = false,
                    ResultCode = CapacityResultCodes.AlreadyReleased,
                    RemainingSeats = existingCourse?.RemainingSeats ?? 0,
                    CapacityVersion = existingCourse?.Version ?? 0
                });
            }

            if (!_courses.TryGetValue(courseId, out var course))
            {
                return Task.FromResult(new SeatOperationResponse
                {
                    Success = false,
                    ResultCode = CapacityResultCodes.CourseNotFound
                });
            }

            if (!course.TryReserveSeat())
            {
                return Task.FromResult(new SeatOperationResponse
                {
                    Success = false,
                    ResultCode = CapacityResultCodes.CourseFull,
                    RemainingSeats = course.RemainingSeats,
                    CapacityVersion = course.Version
                });
            }

            _reservations[registrationId] = new CourseReservation(registrationId, courseId, DateTimeOffset.UtcNow);
            return Task.FromResult(new SeatOperationResponse
            {
                Success = true,
                ResultCode = CapacityResultCodes.Ok,
                RemainingSeats = course.RemainingSeats,
                CapacityVersion = course.Version
            });
        }
    }

    public Task<SeatOperationResponse> ReleaseSeatAsync(Guid registrationId, Guid courseId, CancellationToken ct)
    {
        lock (_gate)
        {
            if (!_reservations.TryGetValue(registrationId, out var existing))
            {
                return Task.FromResult(new SeatOperationResponse
                {
                    Success = false,
                    ResultCode = CapacityResultCodes.ReservationNotFound
                });
            }

            if (existing.CourseId != courseId)
            {
                return Task.FromResult(new SeatOperationResponse
                {
                    Success = false,
                    ResultCode = CapacityResultCodes.RegistrationCourseMismatch
                });
            }

            var course = _courses[courseId];
            if (!existing.TryRelease(DateTimeOffset.UtcNow))
            {
                return Task.FromResult(new SeatOperationResponse
                {
                    Success = true,
                    ResultCode = CapacityResultCodes.AlreadyReleased,
                    RemainingSeats = course.RemainingSeats,
                    CapacityVersion = course.Version
                });
            }

            course.TryReleaseSeat();
            return Task.FromResult(new SeatOperationResponse
            {
                Success = true,
                ResultCode = CapacityResultCodes.Ok,
                RemainingSeats = course.RemainingSeats,
                CapacityVersion = course.Version
            });
        }
    }
}

internal sealed class InMemoryRegistrationAndOutboxStore : IRegistrationRepository, IOutboxRepository
{
    private readonly object _gate = new();
    private readonly HashSet<Guid> _students =
    [
        Guid.Parse("11111111-1111-4111-8111-111111111111"),
        Guid.Parse("11111111-1111-4111-8111-111111111112"),
        Guid.Parse("11111111-1111-4111-8111-111111111113")
    ];

    private readonly Dictionary<Guid, RegDomain> _registrations = new();
    private readonly Dictionary<Guid, OutboxMessage> _outbox = new();

    public void AddStudent(Guid studentId)
    {
        lock (_gate) { _students.Add(studentId); }
    }

    public IReadOnlyList<OutboxMessage> OutboxSnapshot
    {
        get { lock (_gate) { return _outbox.Values.OrderBy(o => o.CreatedAt).ToList(); } }
    }

    public void SeedRegistration(RegDomain reg)
    {
        lock (_gate)
        {
            _students.Add(reg.StudentId);
            _registrations[reg.Id] = reg;
        }
    }

    public void SeedOutbox(OutboxMessage msg)
    {
        lock (_gate) { _outbox[msg.Id] = msg; }
    }

    public Task<bool> StudentExistsAsync(Guid studentId, CancellationToken ct)
    {
        lock (_gate) { return Task.FromResult(_students.Contains(studentId)); }
    }

    public Task<RegDomain?> GetByIdAsync(Guid registrationId, CancellationToken ct)
    {
        lock (_gate)
        {
            _registrations.TryGetValue(registrationId, out var reg);
            return Task.FromResult(reg is null ? null : Clone(reg));
        }
    }

    public Task<RegDomain?> GetByIdempotencyKeyAsync(Guid studentId, string idempotencyKey, CancellationToken ct)
    {
        lock (_gate)
        {
            var match = _registrations.Values.FirstOrDefault(r =>
                r.StudentId == studentId &&
                string.Equals(r.IdempotencyKey, idempotencyKey, StringComparison.Ordinal));
            return Task.FromResult(match is null ? null : Clone(match));
        }
    }

    public Task<IReadOnlyList<RegDomain>> ListByStudentAsync(Guid studentId, bool includeAllStatuses, CancellationToken ct)
    {
        lock (_gate)
        {
            var query = _registrations.Values.Where(r => r.StudentId == studentId);
            if (!includeAllStatuses)
            {
                query = query.Where(r => r.Status == RegistrationStatus.Confirmed);
            }

            IReadOnlyList<RegDomain> result = query.OrderByDescending(r => r.CreatedAt).Select(Clone).ToList();
            return Task.FromResult(result);
        }
    }

    public Task<IReadOnlyList<RegDomain>> GetStuckRegistrationsAsync(DateTimeOffset updatedBefore, int batchSize, CancellationToken ct)
    {
        lock (_gate)
        {
            IReadOnlyList<RegDomain> result = _registrations.Values
                .Where(r => r.Status is RegistrationStatus.Pending or RegistrationStatus.Cancelling && r.UpdatedAt < updatedBefore)
                .OrderBy(r => r.UpdatedAt)
                .Take(batchSize)
                .Select(Clone)
                .ToList();
            return Task.FromResult(result);
        }
    }

    public Task<RegDomain> CreatePendingAsync(RegDomain registration, CancellationToken ct)
    {
        lock (_gate)
        {
            if (registration.IdempotencyKey is not null &&
                _registrations.Values.Any(r =>
                    r.StudentId == registration.StudentId &&
                    string.Equals(r.IdempotencyKey, registration.IdempotencyKey, StringComparison.Ordinal)))
            {
                throw new DuplicateIdempotencyKeyException(registration.StudentId, registration.IdempotencyKey, new Exception("uq_registrations_idempotency_key"));
            }

            if (_registrations.Values.Any(r =>
                    r.StudentId == registration.StudentId &&
                    r.CourseId == registration.CourseId &&
                    r.Status is RegistrationStatus.Pending or RegistrationStatus.Confirmed))
            {
                throw new DuplicateActiveRegistrationException(registration.StudentId, registration.CourseId, new Exception("uq_registrations_active_student_course"));
            }

            _registrations[registration.Id] = Clone(registration);
            return Task.FromResult(Clone(registration));
        }
    }

    public Task MarkConfirmedWithOutboxAsync(Guid registrationId, OutboxMessage outbox, DateTimeOffset now, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_registrations.TryGetValue(registrationId, out var reg) && reg.Status == RegistrationStatus.Pending)
            {
                reg.Confirm(now);
                _outbox[outbox.Id] = outbox;
            }
            return Task.CompletedTask;
        }
    }

    public Task MarkRejectedAsync(Guid registrationId, DateTimeOffset now, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_registrations.TryGetValue(registrationId, out var reg) && reg.Status == RegistrationStatus.Pending)
            {
                reg.Reject(now);
            }
            return Task.CompletedTask;
        }
    }

    public Task<bool> TryBeginCancelAsync(Guid registrationId, DateTimeOffset now, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_registrations.TryGetValue(registrationId, out var reg) && reg.Status == RegistrationStatus.Confirmed)
            {
                reg.BeginCancel(now);
                return Task.FromResult(true);
            }
            return Task.FromResult(false);
        }
    }

    public Task MarkCancelledWithOutboxAsync(Guid registrationId, OutboxMessage outbox, DateTimeOffset now, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_registrations.TryGetValue(registrationId, out var reg) && reg.Status == RegistrationStatus.Cancelling)
            {
                reg.CompleteCancel(now);
                _outbox[outbox.Id] = outbox;
            }
            return Task.CompletedTask;
        }
    }

    public Task<IReadOnlyList<OutboxMessage>> ClaimReadyBatchAsync(int batchSize, DateTimeOffset now, CancellationToken ct)
    {
        lock (_gate)
        {
            var claimed = _outbox.Values
                .Where(m => m.PublishedAt is null && (m.NextRetryAt is null || m.NextRetryAt <= now))
                .OrderBy(m => m.CreatedAt)
                .Take(batchSize)
                .ToList();

            foreach (var msg in claimed)
            {
                msg.NextRetryAt = now.AddSeconds(30);
            }

            return Task.FromResult<IReadOnlyList<OutboxMessage>>(claimed);
        }
    }

    public Task MarkPublishedAsync(Guid outboxId, DateTimeOffset publishedAt, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_outbox.TryGetValue(outboxId, out var msg))
            {
                msg.PublishedAt = publishedAt;
                msg.NextRetryAt = null;
                msg.LastError = null;
            }
            return Task.CompletedTask;
        }
    }

    public Task MarkRetryFailedAsync(Guid outboxId, int nextRetryCount, DateTimeOffset nextRetryAt, string error, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_outbox.TryGetValue(outboxId, out var msg))
            {
                msg.RetryCount = nextRetryCount;
                msg.NextRetryAt = nextRetryAt;
                msg.LastError = error;
            }
            return Task.CompletedTask;
        }
    }

    private static RegDomain Clone(RegDomain r) =>
        RegDomain.Rehydrate(r.Id, r.StudentId, r.CourseId, r.Status, r.IdempotencyKey, r.CreatedAt, r.UpdatedAt);
}

internal sealed class InMemoryAuditRepository : IAuditRepository
{
    private readonly object _gate = new();
    private readonly HashSet<Guid> _processedEvents = new();
    private readonly List<AuditLog> _logs = new();

    public IReadOnlyList<AuditLog> Logs
    {
        get { lock (_gate) { return _logs.ToList(); } }
    }

    public Task<bool> TryRecordAuditAsync(RegistrationEventEnvelope envelope, string rawPayloadJson, CancellationToken ct)
    {
        lock (_gate)
        {
            if (!_processedEvents.Add(envelope.EventId))
            {
                return Task.FromResult(false);
            }

            _logs.Add(new AuditLog(
                Guid.NewGuid(),
                envelope.EventId,
                envelope.EventType,
                envelope.CorrelationId,
                envelope.RegistrationId,
                envelope.StudentId,
                envelope.CourseId,
                envelope.OccurredAt,
                rawPayloadJson));

            return Task.FromResult(true);
        }
    }
}

internal sealed class InMemoryRabbitMqBroker : IRabbitMqEventPublisher
{
    public bool FailNextPublish { get; set; }
    public ConcurrentQueue<OutboxMessage> PublishedMessages { get; } = new();

    public Task PublishAsync(OutboxMessage message, CancellationToken ct)
    {
        if (FailNextPublish)
        {
            throw new InvalidOperationException("Simulated RabbitMQ broker outage.");
        }

        PublishedMessages.Enqueue(message);
        return Task.CompletedTask;
    }
}

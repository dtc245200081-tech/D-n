namespace Registration.Api.Domain;

public enum RegistrationStatus
{
    Pending = 1,
    Confirmed = 2,
    Cancelling = 3,
    Cancelled = 4,
    Rejected = 5
}

public sealed record Student(Guid Id, string StudentCode, string FullName, string Email);

public sealed class Registration
{
    public Guid Id { get; private set; }
    public Guid StudentId { get; private set; }
    public Guid CourseId { get; private set; }
    public RegistrationStatus Status { get; private set; }
    public string? IdempotencyKey { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    private Registration(
        Guid id,
        Guid studentId,
        Guid courseId,
        RegistrationStatus status,
        string? idempotencyKey,
        DateTimeOffset createdAt,
        DateTimeOffset updatedAt)
    {
        Id = id;
        StudentId = studentId;
        CourseId = courseId;
        Status = status;
        IdempotencyKey = idempotencyKey;
        CreatedAt = createdAt;
        UpdatedAt = updatedAt;
    }

    public static Registration CreatePending(
        Guid id,
        Guid studentId,
        Guid courseId,
        string? idempotencyKey,
        DateTimeOffset now)
    {
        if (id == Guid.Empty) throw new ArgumentException("Registration Id cannot be empty.", nameof(id));
        if (studentId == Guid.Empty) throw new ArgumentException("StudentId cannot be empty.", nameof(studentId));
        if (courseId == Guid.Empty) throw new ArgumentException("CourseId cannot be empty.", nameof(courseId));

        return new Registration(id, studentId, courseId, RegistrationStatus.Pending, idempotencyKey, now, now);
    }

    public static Registration Rehydrate(
        Guid id,
        Guid studentId,
        Guid courseId,
        RegistrationStatus status,
        string? idempotencyKey,
        DateTimeOffset createdAt,
        DateTimeOffset updatedAt) =>
        new(id, studentId, courseId, status, idempotencyKey, createdAt, updatedAt);

    public void Confirm(DateTimeOffset now)
    {
        if (Status != RegistrationStatus.Pending)
            throw new InvalidOperationException($"Cannot transition from {Status} to Confirmed.");

        Status = RegistrationStatus.Confirmed;
        UpdatedAt = now;
    }

    public void Reject(DateTimeOffset now)
    {
        if (Status != RegistrationStatus.Pending)
            throw new InvalidOperationException($"Cannot transition from {Status} to Rejected.");

        Status = RegistrationStatus.Rejected;
        UpdatedAt = now;
    }

    public void BeginCancel(DateTimeOffset now)
    {
        if (Status != RegistrationStatus.Confirmed)
            throw new InvalidOperationException($"Cannot transition from {Status} to Cancelling.");

        Status = RegistrationStatus.Cancelling;
        UpdatedAt = now;
    }

    public void CompleteCancel(DateTimeOffset now)
    {
        if (Status != RegistrationStatus.Cancelling)
            throw new InvalidOperationException($"Cannot transition from {Status} to Cancelled.");

        Status = RegistrationStatus.Cancelled;
        UpdatedAt = now;
    }
}

public sealed class OutboxMessage
{
    public Guid Id { get; init; }
    public string EventType { get; init; } = string.Empty;
    public string RoutingKey { get; init; } = string.Empty;
    public string CorrelationId { get; init; } = string.Empty;
    public string PayloadJson { get; init; } = string.Empty;
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? PublishedAt { get; set; }
    public int RetryCount { get; set; }
    public DateTimeOffset? NextRetryAt { get; set; }
    public string? LastError { get; set; }
}

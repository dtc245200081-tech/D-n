namespace Shared.Contracts.Events;

public static class RegistrationEventTypes
{
    public const string RegistrationCreated = "RegistrationCreated";
    public const string RegistrationCancelled = "RegistrationCancelled";
}

public static class RabbitMqTopology
{
    public const string ExchangeName = "registration.events";
    public const string ExchangeType = "topic";

    public const string RoutingKeyCreated = "registration.created";
    public const string RoutingKeyCancelled = "registration.cancelled";

    public const string NotificationQueue = "registration.notification.queue";
    public const string AuditQueue = "registration.audit.queue";
}

public static class CapacityResultCodes
{
    public const string Ok = "OK";
    public const string CourseNotFound = "COURSE_NOT_FOUND";
    public const string CourseFull = "COURSE_FULL";
    public const string ReservationNotFound = "RESERVATION_NOT_FOUND";
    public const string AlreadyReleased = "ALREADY_RELEASED";
    public const string RegistrationCourseMismatch = "REGISTRATION_COURSE_MISMATCH";
}

public sealed record RegistrationEventEnvelope(
    Guid EventId,
    string EventType,
    int SchemaVersion,
    DateTimeOffset OccurredAt,
    string CorrelationId,
    Guid RegistrationId,
    Guid StudentId,
    Guid CourseId,
    int RemainingSeats,
    long CapacityVersion);

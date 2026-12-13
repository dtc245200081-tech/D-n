namespace Shared.Contracts.Realtime;

public static class SignalRContract
{
    public const string HubEndpoint = "/hubs/courses";
    public const string CourseUpdatedEvent = "courseUpdated";

    public static string CourseGroup(Guid courseId) => $"course:{courseId:D}";
}

public sealed record CourseUpdatedMessage(
    Guid CourseId,
    string EventType,
    int RemainingSeats,
    long CapacityVersion,
    DateTimeOffset OccurredAt);

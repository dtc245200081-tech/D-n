using System.Text.Json;
using CourseCapacity.Contracts;
using Shared.Contracts.Events;
using Shared.Contracts.Realtime;
using Xunit;

namespace IntegrationTests;

public class ContractSmokeTests
{
    private static readonly JsonSerializerOptions CamelCaseJson = new(JsonSerializerDefaults.Web);

    [Fact]
    public void RabbitMqTopology_MatchesFrozenV1Names()
    {
        Assert.Equal("registration.events", RabbitMqTopology.ExchangeName);
        Assert.Equal("topic", RabbitMqTopology.ExchangeType);
        Assert.Equal("registration.created", RabbitMqTopology.RoutingKeyCreated);
        Assert.Equal("registration.cancelled", RabbitMqTopology.RoutingKeyCancelled);
        Assert.Equal("registration.notification.queue", RabbitMqTopology.NotificationQueue);
        Assert.Equal("registration.audit.queue", RabbitMqTopology.AuditQueue);
    }

    [Fact]
    public void SignalRContract_FormatsCourseGroupDeterministically()
    {
        var courseId = Guid.Parse("22222222-2222-4222-8222-222222222221");
        Assert.Equal("/hubs/courses", SignalRContract.HubEndpoint);
        Assert.Equal("courseUpdated", SignalRContract.CourseUpdatedEvent);
        Assert.Equal("course:22222222-2222-4222-8222-222222222221", SignalRContract.CourseGroup(courseId));
    }

    [Fact]
    public void EventEnvelope_SerializesAllRequiredV1Fields()
    {
        var envelope = new RegistrationEventEnvelope(
            EventId: Guid.NewGuid(),
            EventType: RegistrationEventTypes.RegistrationCreated,
            SchemaVersion: 1,
            OccurredAt: DateTimeOffset.UtcNow,
            CorrelationId: "corr-123",
            RegistrationId: Guid.NewGuid(),
            StudentId: Guid.NewGuid(),
            CourseId: Guid.NewGuid(),
            RemainingSeats: 19,
            CapacityVersion: 12);

        var json = JsonSerializer.Serialize(envelope, CamelCaseJson);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        string[] expectedFields =
        [
            "eventId", "eventType", "schemaVersion", "occurredAt", "correlationId",
            "registrationId", "studentId", "courseId", "remainingSeats", "capacityVersion"
        ];

        foreach (var field in expectedFields)
        {
            Assert.True(root.TryGetProperty(field, out _), $"Missing field '{field}' in event envelope.");
        }
    }

    [Fact]
    public void GrpcProtoContract_TypesAreGeneratedAndUsable()
    {
        var req = new ReserveSeatRequest
        {
            RegistrationId = Guid.NewGuid().ToString("D"),
            CourseId = Guid.NewGuid().ToString("D")
        };
        var resp = new SeatOperationResponse
        {
            Success = true,
            ResultCode = CapacityResultCodes.Ok,
            RemainingSeats = 19,
            CapacityVersion = 12
        };

        Assert.False(string.IsNullOrWhiteSpace(req.RegistrationId));
        Assert.Equal("OK", resp.ResultCode);
    }
}

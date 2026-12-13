using CourseCapacity.Contracts;
using Grpc.Core;
using Microsoft.AspNetCore.SignalR;
using Shared.Contracts.Observability;
using Shared.Contracts.Realtime;

namespace Notification.Service.Hubs;

public sealed class CourseHub(
    CourseCapacity.Contracts.CourseCapacity.CourseCapacityClient capacityClient,
    ILogger<CourseHub> logger) : Hub
{
    public async Task SubscribeCourse(string courseId)
    {
        if (!Guid.TryParse(courseId, out var parsedCourseId))
        {
            throw new HubException("Invalid courseId UUID format.");
        }

        var headers = new Metadata
        {
            { CorrelationConstants.GrpcMetadataKey, Context.ConnectionId }
        };

        CourseResponse response;
        try
        {
            // Recommended by spec (Mục 8.2): verify course existence via Capacity Service
            response = await capacityClient.GetCourseAsync(
                new GetCourseRequest { CourseId = parsedCourseId.ToString("D") },
                headers: headers,
                deadline: DateTime.UtcNow.AddSeconds(3),
                cancellationToken: Context.ConnectionAborted);
        }
        catch (RpcException ex)
        {
            logger.LogWarning(ex, "Failed to verify course {CourseId} via gRPC during SubscribeCourse.", parsedCourseId);
            throw new HubException("Course capacity service is temporarily unavailable.");
        }

        if (response.Course is null)
        {
            throw new HubException($"Course '{parsedCourseId:D}' does not exist.");
        }

        var groupName = SignalRContract.CourseGroup(parsedCourseId);
        await Groups.AddToGroupAsync(Context.ConnectionId, groupName, Context.ConnectionAborted);

        logger.LogInformation(
            "Connection {ConnectionId} subscribed to group {GroupName}.",
            Context.ConnectionId, groupName);
    }

    public async Task UnsubscribeCourse(string courseId)
    {
        if (!Guid.TryParse(courseId, out var parsedCourseId))
        {
            throw new HubException("Invalid courseId UUID format.");
        }

        var groupName = SignalRContract.CourseGroup(parsedCourseId);
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, groupName, Context.ConnectionAborted);

        logger.LogInformation(
            "Connection {ConnectionId} unsubscribed from group {GroupName}.",
            Context.ConnectionId, groupName);
    }
}

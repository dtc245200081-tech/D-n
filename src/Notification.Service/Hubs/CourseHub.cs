using System.Diagnostics;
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

        var sw = Stopwatch.StartNew();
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
            sw.Stop();
            logger.LogWarning(
                ex,
                "Service={ServiceName} Operation={Operation} CorrelationId={CorrelationId} CourseId={CourseId} ErrorCode={ErrorCode} DurationMs={DurationMs}",
                "Notification.Service", "SubscribeCourse", Context.ConnectionId, parsedCourseId, "CAPACITY_SERVICE_UNAVAILABLE", sw.ElapsedMilliseconds);
            throw new HubException("Course capacity service is temporarily unavailable.");
        }

        if (response.Course is null)
        {
            sw.Stop();
            logger.LogWarning(
                "Service={ServiceName} Operation={Operation} CorrelationId={CorrelationId} CourseId={CourseId} ErrorCode={ErrorCode} DurationMs={DurationMs}",
                "Notification.Service", "SubscribeCourse", Context.ConnectionId, parsedCourseId, "COURSE_NOT_FOUND", sw.ElapsedMilliseconds);
            throw new HubException($"Course '{parsedCourseId:D}' does not exist.");
        }

        var groupName = SignalRContract.CourseGroup(parsedCourseId);
        await Groups.AddToGroupAsync(Context.ConnectionId, groupName, Context.ConnectionAborted);
        sw.Stop();

        logger.LogInformation(
            "Service={ServiceName} Operation={Operation} CorrelationId={CorrelationId} CourseId={CourseId} Result={Result} DurationMs={DurationMs}",
            "Notification.Service", "SubscribeCourse", Context.ConnectionId, parsedCourseId, "Subscribed", sw.ElapsedMilliseconds);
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
            "Service={ServiceName} Operation={Operation} CorrelationId={CorrelationId} CourseId={CourseId} Result={Result} DurationMs={DurationMs}",
            "Notification.Service", "UnsubscribeCourse", Context.ConnectionId, parsedCourseId, "Unsubscribed", 0);
    }
}

using System.Diagnostics;
using CourseCapacity.Contracts;
using CourseCapacity.Service.Persistence;
using Grpc.Core;
using Shared.Contracts.Observability;

namespace CourseCapacity.Service.Grpc;

public sealed class CourseCapacityGrpcService(
    ICourseCapacityRepository repository,
    ILogger<CourseCapacityGrpcService> logger)
    : CourseCapacity.Contracts.CourseCapacity.CourseCapacityBase
{
    public override async Task<ListCoursesResponse> ListCourses(ListCoursesRequest request, ServerCallContext context)
    {
        var page = request.Page < 1 ? 1 : request.Page;
        var pageSize = request.PageSize is < 1 or > 100 ? 20 : request.PageSize;
        var correlationId = context.RequestHeaders.GetValue(CorrelationConstants.GrpcMetadataKey) ?? "missing";
        var sw = Stopwatch.StartNew();

        var (items, totalCount) = await repository.ListCoursesAsync(page, pageSize, context.CancellationToken);
        sw.Stop();
        var response = new ListCoursesResponse { TotalCount = totalCount };
        response.Courses.AddRange(items.Select(MapCourse));

        logger.LogInformation(
            "Service={ServiceName} Operation={Operation} CorrelationId={CorrelationId} Result={Result} TotalCount={TotalCount} DurationMs={DurationMs}",
            "CourseCapacity.Service", "ListCourses", correlationId, "OK", totalCount, sw.ElapsedMilliseconds);

        return response;
    }

    public override async Task<CourseResponse> GetCourse(GetCourseRequest request, ServerCallContext context)
    {
        var correlationId = context.RequestHeaders.GetValue(CorrelationConstants.GrpcMetadataKey) ?? "missing";
        if (!Guid.TryParse(request.CourseId, out var courseId))
        {
            logger.LogWarning(
                "Service={ServiceName} Operation={Operation} CorrelationId={CorrelationId} ErrorCode={ErrorCode}",
                "CourseCapacity.Service", "GetCourse", correlationId, "INVALID_ARGUMENT");
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Invalid course_id UUID."));
        }

        var sw = Stopwatch.StartNew();
        var course = await repository.GetCourseAsync(courseId, context.CancellationToken);
        sw.Stop();

        logger.LogInformation(
            "Service={ServiceName} Operation={Operation} CorrelationId={CorrelationId} CourseId={CourseId} Result={Result} DurationMs={DurationMs}",
            "CourseCapacity.Service", "GetCourse", correlationId, courseId, course is null ? "NotFound" : "OK", sw.ElapsedMilliseconds);

        return course is null
            ? new CourseResponse()
            : new CourseResponse { Course = MapCourse(course) };
    }

    public override async Task<SeatOperationResponse> ReserveSeat(ReserveSeatRequest request, ServerCallContext context)
    {
        if (!Guid.TryParse(request.RegistrationId, out var registrationId) ||
            !Guid.TryParse(request.CourseId, out var courseId))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Invalid registration_id or course_id UUID."));
        }

        var correlationId = context.RequestHeaders.GetValue(CorrelationConstants.GrpcMetadataKey) ?? "missing";
        var sw = Stopwatch.StartNew();
        var response = await repository.ReserveSeatAsync(registrationId, courseId, context.CancellationToken);
        sw.Stop();

        logger.LogInformation(
            "Service={ServiceName} Operation={Operation} CorrelationId={CorrelationId} RegistrationId={RegistrationId} CourseId={CourseId} Result={Result} RemainingSeats={RemainingSeats} CapacityVersion={CapacityVersion} DurationMs={DurationMs}",
            "CourseCapacity.Service", "ReserveSeat", correlationId, registrationId, courseId, response.ResultCode, response.RemainingSeats, response.CapacityVersion, sw.ElapsedMilliseconds);

        return response;
    }

    public override async Task<SeatOperationResponse> ReleaseSeat(ReleaseSeatRequest request, ServerCallContext context)
    {
        if (!Guid.TryParse(request.RegistrationId, out var registrationId) ||
            !Guid.TryParse(request.CourseId, out var courseId))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Invalid registration_id or course_id UUID."));
        }

        var correlationId = context.RequestHeaders.GetValue(CorrelationConstants.GrpcMetadataKey) ?? "missing";
        var sw = Stopwatch.StartNew();
        var response = await repository.ReleaseSeatAsync(registrationId, courseId, context.CancellationToken);
        sw.Stop();

        logger.LogInformation(
            "Service={ServiceName} Operation={Operation} CorrelationId={CorrelationId} RegistrationId={RegistrationId} CourseId={CourseId} Result={Result} RemainingSeats={RemainingSeats} CapacityVersion={CapacityVersion} DurationMs={DurationMs}",
            "CourseCapacity.Service", "ReleaseSeat", correlationId, registrationId, courseId, response.ResultCode, response.RemainingSeats, response.CapacityVersion, sw.ElapsedMilliseconds);

        return response;
    }

    private static Course MapCourse(Domain.Course c) => new()
    {
        Id = c.Id.ToString("D"),
        CourseCode = c.CourseCode,
        CourseName = c.CourseName,
        Capacity = c.Capacity,
        RegisteredCount = c.RegisteredCount,
        RemainingSeats = c.RemainingSeats,
        CapacityVersion = c.Version
    };
}

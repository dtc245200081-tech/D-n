using Grpc.Core;
using Registration.Api.Application;
using Shared.Contracts.Errors;
using Shared.Contracts.Observability;

namespace Registration.Api.Endpoints;

public static class RegistrationEndpoints
{
    public static IEndpointRouteBuilder MapRegistrationApi(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api");

        api.MapGet("/courses", async (
            int? page,
            int? pageSize,
            HttpContext http,
            ICapacityGrpcClient capacityClient,
            CancellationToken ct) =>
        {
            var correlationId = GetCorrelationId(http);
            var safePage = page is null or < 1 ? 1 : page.Value;
            var safePageSize = pageSize is null or < 1 or > 100 ? 20 : pageSize.Value;

            try
            {
                var result = await capacityClient.ListCoursesAsync(safePage, safePageSize, correlationId, ct);
                return Results.Ok(result);
            }
            catch (RpcException ex)
            {
                return MapGrpcFailure(ex, correlationId);
            }
        });

        api.MapGet("/courses/{id:guid}", async (
            Guid id,
            HttpContext http,
            ICapacityGrpcClient capacityClient,
            CancellationToken ct) =>
        {
            var correlationId = GetCorrelationId(http);
            try
            {
                var course = await capacityClient.GetCourseAsync(id, correlationId, ct);
                return course is null
                    ? CreateProblem(StatusCodes.Status404NotFound, ApiErrorCodes.CourseNotFound, "Course not found.", $"Course '{id:D}' does not exist.", correlationId)
                    : Results.Ok(course);
            }
            catch (RpcException ex)
            {
                return MapGrpcFailure(ex, correlationId);
            }
        });

        api.MapPost("/registrations", (CreateRegistrationRequest request) =>
            Results.StatusCode(StatusCodes.Status501NotImplemented));

        api.MapDelete("/registrations/{id:guid}", (Guid id) =>
            Results.StatusCode(StatusCodes.Status501NotImplemented));

        api.MapGet("/students/{studentId:guid}/registrations", (Guid studentId, string? status) =>
            Results.StatusCode(StatusCodes.Status501NotImplemented));

        app.MapGet("/health/live", () => Results.Ok(new { status = "live", service = "Registration.Api" }));
        app.MapGet("/health/ready", (IConfiguration config) =>
        {
            var hasConn = !string.IsNullOrWhiteSpace(config.GetConnectionString("Registration"));
            return hasConn
                ? Results.Ok(new { status = "ready", service = "Registration.Api" })
                : Results.Problem("ConnectionStrings:Registration is not configured.", statusCode: StatusCodes.Status503ServiceUnavailable);
        });

        return app;
    }

    private static IResult MapGrpcFailure(RpcException ex, string correlationId)
    {
        var status = ex.StatusCode == StatusCode.DeadlineExceeded
            ? StatusCodes.Status504GatewayTimeout
            : StatusCodes.Status503ServiceUnavailable;

        return CreateProblem(
            status,
            ApiErrorCodes.CapacityServiceUnavailable,
            "Capacity service unavailable",
            $"CourseCapacity service call failed ({ex.StatusCode}).",
            correlationId);
    }

    private static IResult CreateProblem(int status, string code, string title, string detail, string traceId) =>
        Results.Json(
            new ApiProblemDetails(
                Type: $"https://example.local/problems/{code.ToLowerInvariant().Replace('_', '-')}",
                Title: title,
                Status: status,
                Code: code,
                Detail: detail,
                TraceId: traceId),
            contentType: "application/problem+json",
            statusCode: status);

    private static string GetCorrelationId(HttpContext http) =>
        http.Items[CorrelationConstants.HeaderName]?.ToString() ?? http.TraceIdentifier;
}

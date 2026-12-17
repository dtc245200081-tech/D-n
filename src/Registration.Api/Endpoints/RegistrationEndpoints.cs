using Grpc.Core;
using Npgsql;
using Registration.Api.Application;
using Registration.Api.Domain;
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

        api.MapPost("/registrations", HandleCreateRegistrationAsync);
        api.MapDelete("/registrations/{id:guid}", HandleCancelRegistrationAsync);
        api.MapGet("/students/{studentId:guid}/registrations", HandleListStudentRegistrationsAsync);

        app.MapGet("/health/live", () => Results.Ok(new { status = "live", service = "Registration.Api" }));
        app.MapGet("/health/ready", async (IServiceProvider sp, IConfiguration config, CancellationToken ct) =>
        {
            var connStr = config.GetConnectionString("Registration");
            if (string.IsNullOrWhiteSpace(connStr))
            {
                return Results.Problem("ConnectionStrings:Registration is not configured.", statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            var dataSource = sp.GetService<NpgsqlDataSource>();
            if (dataSource is not null)
            {
                try
                {
                    await using var conn = await dataSource.OpenConnectionAsync(ct);
                    await using var cmd = new NpgsqlCommand("SELECT 1;", conn);
                    await cmd.ExecuteScalarAsync(ct);
                }
                catch (Exception ex)
                {
                    return Results.Problem($"Registration DB readiness check failed: {ex.Message}", statusCode: StatusCodes.Status503ServiceUnavailable);
                }
            }

            return Results.Ok(new { status = "ready", service = "Registration.Api" });
        });

        return app;
    }

    private static async Task<IResult> HandleCreateRegistrationAsync(
        CreateRegistrationRequest request,
        HttpContext http,
        IRegistrationRepository repository,
        IRegistrationSagaService saga,
        ICapacityGrpcClient capacityClient,
        CancellationToken ct)
    {
        var correlationId = GetCorrelationId(http);

        if (request.StudentId == Guid.Empty || request.CourseId == Guid.Empty)
        {
            return CreateProblem(
                StatusCodes.Status400BadRequest,
                ApiErrorCodes.ValidationError,
                "Invalid registration request.",
                "Both studentId and courseId must be valid non-empty UUIDs.",
                correlationId);
        }

        var rawIdempotencyKey = http.Request.Headers["Idempotency-Key"].FirstOrDefault()?.Trim();
        var idempotencyKey = string.IsNullOrWhiteSpace(rawIdempotencyKey) ? null : rawIdempotencyKey;
        if (idempotencyKey is not null && idempotencyKey.Length > 128)
        {
            return CreateProblem(
                StatusCodes.Status400BadRequest,
                ApiErrorCodes.ValidationError,
                "Invalid Idempotency-Key header.",
                "Idempotency-Key must not exceed 128 characters.",
                correlationId);
        }

        if (!await repository.StudentExistsAsync(request.StudentId, ct))
        {
            return CreateProblem(
                StatusCodes.Status404NotFound,
                ApiErrorCodes.StudentNotFound,
                "Student not found.",
                $"Student '{request.StudentId:D}' does not exist.",
                correlationId);
        }

        if (idempotencyKey is not null)
        {
            var existingByKey = await repository.GetByIdempotencyKeyAsync(request.StudentId, idempotencyKey, ct);
            if (existingByKey is not null)
            {
                return await ReplayIdempotentRegistrationAsync(
                    existingByKey,
                    request.CourseId,
                    correlationId,
                    saga,
                    capacityClient,
                    ct);
            }
        }

        var now = DateTimeOffset.UtcNow;
        var pending = Domain.Registration.CreatePending(
            Guid.NewGuid(),
            request.StudentId,
            request.CourseId,
            idempotencyKey,
            now);

        try
        {
            await repository.CreatePendingAsync(pending, ct);
        }
        catch (DuplicateIdempotencyKeyException) when (idempotencyKey is not null)
        {
            var existingByKey = await repository.GetByIdempotencyKeyAsync(request.StudentId, idempotencyKey, ct);
            if (existingByKey is not null)
            {
                return await ReplayIdempotentRegistrationAsync(
                    existingByKey,
                    request.CourseId,
                    correlationId,
                    saga,
                    capacityClient,
                    ct);
            }

            throw;
        }
        catch (DuplicateActiveRegistrationException)
        {
            return CreateProblem(
                StatusCodes.Status409Conflict,
                ApiErrorCodes.DuplicateRegistration,
                "Duplicate registration.",
                $"Student '{request.StudentId:D}' already has an active or pending registration for course '{request.CourseId:D}'.",
                correlationId);
        }

        return await ExecuteReserveOutcomeAsync(pending, correlationId, saga, ct);
    }

    private static async Task<IResult> ReplayIdempotentRegistrationAsync(
        Domain.Registration existing,
        Guid requestedCourseId,
        string correlationId,
        IRegistrationSagaService saga,
        ICapacityGrpcClient capacityClient,
        CancellationToken ct)
    {
        if (existing.CourseId != requestedCourseId)
        {
            return CreateProblem(
                StatusCodes.Status409Conflict,
                ApiErrorCodes.InvalidStateTransition,
                "Idempotency-Key conflict.",
                "Idempotency-Key was already used for a different courseId.",
                correlationId);
        }

        switch (existing.Status)
        {
            case RegistrationStatus.Confirmed:
                try
                {
                    var course = await capacityClient.GetCourseAsync(existing.CourseId, correlationId, ct);
                    return Results.Created(
                        $"/api/registrations/{existing.Id:D}",
                        new CreateRegistrationResponse(
                            existing.Id,
                            RegistrationStatus.Confirmed.ToString(),
                            existing.CourseId,
                            course?.RemainingSeats ?? 0,
                            course?.CapacityVersion ?? 0));
                }
                catch (RpcException ex)
                {
                    return MapGrpcFailure(ex, correlationId);
                }

            case RegistrationStatus.Pending:
                return await ExecuteReserveOutcomeAsync(existing, correlationId, saga, ct);

            case RegistrationStatus.Rejected:
                return CreateProblem(
                    StatusCodes.Status409Conflict,
                    ApiErrorCodes.CourseFull,
                    "Registration was previously rejected.",
                    $"Registration '{existing.Id:D}' was already rejected.",
                    correlationId);

            default:
                return CreateProblem(
                    StatusCodes.Status409Conflict,
                    ApiErrorCodes.InvalidStateTransition,
                    "Registration already cancelled.",
                    $"Registration '{existing.Id:D}' is in state '{existing.Status}'.",
                    correlationId);
        }
    }

    private static async Task<IResult> ExecuteReserveOutcomeAsync(
        Domain.Registration registration,
        string correlationId,
        IRegistrationSagaService saga,
        CancellationToken ct)
    {
        ReserveOutcome outcome;
        try
        {
            outcome = await saga.ReserveAndCompleteAsync(registration, correlationId, ct);
        }
        catch (RpcException ex)
        {
            return MapGrpcFailure(ex, correlationId);
        }

        return outcome.Kind switch
        {
            ReserveOutcomeKind.Confirmed => Results.Created(
                $"/api/registrations/{registration.Id:D}",
                new CreateRegistrationResponse(
                    registration.Id,
                    RegistrationStatus.Confirmed.ToString(),
                    registration.CourseId,
                    outcome.RemainingSeats,
                    outcome.CapacityVersion)),

            ReserveOutcomeKind.CourseFull => CreateProblem(
                StatusCodes.Status409Conflict,
                ApiErrorCodes.CourseFull,
                "Course is full",
                "Lớp học phần đã đủ chỗ.",
                correlationId),

            ReserveOutcomeKind.CourseNotFound => CreateProblem(
                StatusCodes.Status404NotFound,
                ApiErrorCodes.CourseNotFound,
                "Course not found.",
                $"Course '{registration.CourseId:D}' does not exist.",
                correlationId),

            _ => CreateProblem(
                StatusCodes.Status409Conflict,
                ApiErrorCodes.InvalidStateTransition,
                "Registration rejected.",
                $"Seat reservation failed with code '{outcome.ResultCode}'.",
                correlationId)
        };
    }

    private static async Task<IResult> HandleCancelRegistrationAsync(
        Guid id,
        HttpContext http,
        IRegistrationRepository repository,
        IRegistrationSagaService saga,
        ICapacityGrpcClient capacityClient,
        CancellationToken ct)
    {
        var correlationId = GetCorrelationId(http);
        var registration = await repository.GetByIdAsync(id, ct);
        if (registration is null)
        {
            return CreateProblem(
                StatusCodes.Status404NotFound,
                ApiErrorCodes.RegistrationNotFound,
                "Registration not found.",
                $"Registration '{id:D}' does not exist.",
                correlationId);
        }

        if (registration.Status == RegistrationStatus.Cancelled)
        {
            return await BuildIdempotentCancelledResponseAsync(registration, correlationId, capacityClient, ct);
        }

        if (registration.Status is RegistrationStatus.Pending or RegistrationStatus.Rejected)
        {
            return CreateProblem(
                StatusCodes.Status409Conflict,
                ApiErrorCodes.InvalidStateTransition,
                "Registration cannot be cancelled.",
                $"Registration '{id:D}' is in state '{registration.Status}'.",
                correlationId);
        }

        if (registration.Status == RegistrationStatus.Confirmed)
        {
            var acquired = await repository.TryBeginCancelAsync(id, DateTimeOffset.UtcNow, ct);
            if (!acquired)
            {
                var reloaded = await repository.GetByIdAsync(id, ct);
                if (reloaded?.Status == RegistrationStatus.Cancelled)
                {
                    return await BuildIdempotentCancelledResponseAsync(reloaded, correlationId, capacityClient, ct);
                }

                if (reloaded?.Status != RegistrationStatus.Cancelling)
                {
                    return CreateProblem(
                        StatusCodes.Status409Conflict,
                        ApiErrorCodes.InvalidStateTransition,
                        "Registration state conflict.",
                        $"Registration '{id:D}' cannot transition to Cancelling from '{reloaded?.Status}'.",
                        correlationId);
                }

                registration = reloaded;
            }
        }

        CancelOutcome outcome;
        try
        {
            outcome = await saga.ReleaseAndCompleteAsync(registration, correlationId, ct);
        }
        catch (RpcException ex)
        {
            return MapGrpcFailure(ex, correlationId);
        }

        if (!outcome.Succeeded)
        {
            return CreateProblem(
                StatusCodes.Status409Conflict,
                ApiErrorCodes.InvalidStateTransition,
                "Seat release failed.",
                $"CourseCapacity ReleaseSeat returned '{outcome.ResultCode}'.",
                correlationId);
        }

        return Results.Ok(new CancelRegistrationResponse(
            registration.Id,
            RegistrationStatus.Cancelled.ToString(),
            outcome.RemainingSeats,
            outcome.CapacityVersion));
    }

    private static async Task<IResult> BuildIdempotentCancelledResponseAsync(
        Domain.Registration registration,
        string correlationId,
        ICapacityGrpcClient capacityClient,
        CancellationToken ct)
    {
        try
        {
            var course = await capacityClient.GetCourseAsync(registration.CourseId, correlationId, ct);
            return Results.Ok(new CancelRegistrationResponse(
                registration.Id,
                RegistrationStatus.Cancelled.ToString(),
                course?.RemainingSeats ?? 0,
                course?.CapacityVersion ?? 0));
        }
        catch (RpcException ex)
        {
            return MapGrpcFailure(ex, correlationId);
        }
    }

    private static async Task<IResult> HandleListStudentRegistrationsAsync(
        Guid studentId,
        string? status,
        HttpContext http,
        IRegistrationRepository repository,
        ICapacityGrpcClient capacityClient,
        CancellationToken ct)
    {
        var correlationId = GetCorrelationId(http);
        var normalizedStatus = string.IsNullOrWhiteSpace(status) ? "active" : status.Trim().ToLowerInvariant();
        if (normalizedStatus is not ("active" or "all"))
        {
            return CreateProblem(
                StatusCodes.Status400BadRequest,
                ApiErrorCodes.ValidationError,
                "Invalid status filter.",
                "Query parameter 'status' must be 'active' or 'all'.",
                correlationId);
        }

        if (!await repository.StudentExistsAsync(studentId, ct))
        {
            return CreateProblem(
                StatusCodes.Status404NotFound,
                ApiErrorCodes.StudentNotFound,
                "Student not found.",
                $"Student '{studentId:D}' does not exist.",
                correlationId);
        }

        var includeAll = normalizedStatus == "all";
        var registrations = await repository.ListByStudentAsync(studentId, includeAll, ct);

        var courseLookup = new Dictionary<Guid, CourseDto?>();
        if (registrations.Count > 0)
        {
            try
            {
                var distinctCourseIds = registrations.Select(r => r.CourseId).Distinct().ToList();
                var courseTasks = distinctCourseIds.Select(async courseId =>
                    (courseId, course: await capacityClient.GetCourseAsync(courseId, correlationId, ct)));
                var resolved = await Task.WhenAll(courseTasks);
                foreach (var (courseId, course) in resolved)
                {
                    courseLookup[courseId] = course;
                }
            }
            catch (RpcException ex)
            {
                return MapGrpcFailure(ex, correlationId);
            }
        }

        var items = registrations
            .Select(r =>
            {
                courseLookup.TryGetValue(r.CourseId, out var course);
                return new StudentRegistrationItemDto(
                    r.Id,
                    r.CourseId,
                    course?.CourseCode ?? "UNKNOWN",
                    course?.CourseName ?? "Unknown Course",
                    r.Status.ToString(),
                    r.CreatedAt);
            })
            .ToList();

        return Results.Ok(new StudentRegistrationsResponse(studentId, items));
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

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CourseCapacity.Service.Grpc;
using CourseCapacity.Service.Persistence;
using Grpc.Core;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Registration.Api.Application;
using Registration.Api.Domain;
using Registration.Api.Endpoints;
using Shared.Contracts.Errors;
using Shared.Contracts.Events;
using Shared.Contracts.Observability;
using Xunit;
using RegDomain = Registration.Api.Domain.Registration;

namespace IntegrationTests;

public sealed class Stage3CoreServicesTests : IDisposable
{
    private static readonly Guid Student1 = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly Guid Student2 = Guid.Parse("11111111-1111-4111-8111-111111111112");
    private static readonly Guid CourseIT401 = Guid.Parse("22222222-2222-4222-8222-222222222221");
    private static readonly Guid CourseIT402Full = Guid.Parse("22222222-2222-4222-8222-222222222222");
    private static readonly Guid CourseIT403LastSeat = Guid.Parse("22222222-2222-4222-8222-222222222223");

    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    private readonly InMemoryCourseCapacityRepository _capacityRepo = new();
    private readonly InMemoryRegistrationAndOutboxStore _regStore = new();
    private readonly WebApplicationFactory<CourseCapacityGrpcService> _capacityFactory;
    private readonly WebApplicationFactory<RegistrationSagaService> _registrationFactory;
    private readonly HttpClient _http;

    public Stage3CoreServicesTests()
    {
        _capacityFactory = new WebApplicationFactory<CourseCapacityGrpcService>()
            .WithWebHostBuilder(builder =>
            {
                builder.ConfigureTestServices(services =>
                {
                    services.RemoveAll<ICourseCapacityRepository>();
                    services.AddSingleton<ICourseCapacityRepository>(_capacityRepo);
                });
            });

        _registrationFactory = new WebApplicationFactory<RegistrationSagaService>()
            .WithWebHostBuilder(builder =>
            {
                builder.ConfigureTestServices(services =>
                {
                    services.RemoveAll<IRegistrationRepository>();
                    services.RemoveAll<IOutboxRepository>();
                    services.AddSingleton<IRegistrationRepository>(_regStore);
                    services.AddSingleton<IOutboxRepository>(_regStore);

                    services.AddGrpcClient<CourseCapacity.Contracts.CourseCapacity.CourseCapacityClient>(o =>
                    {
                        o.Address = new Uri("http://localhost");
                    }).ConfigurePrimaryHttpMessageHandler(() =>
                        new TestServerGrpcHandler(_capacityFactory.Server.CreateHandler()));
                });
            });

        _http = _registrationFactory.CreateClient();
    }

    public void Dispose()
    {
        _http.Dispose();
        _registrationFactory.Dispose();
        _capacityFactory.Dispose();
    }

    [Fact]
    public async Task TC01_TC02_ListAndGetCourses_ReturnsSeededCoursesAnd404ForMissing()
    {
        var listResp = await _http.GetAsync("/api/courses?page=1&pageSize=20");
        Assert.Equal(HttpStatusCode.OK, listResp.StatusCode);

        var paged = await listResp.Content.ReadFromJsonAsync<PagedCoursesResponse>(JsonOpts);
        Assert.NotNull(paged);
        Assert.Equal(3, paged.TotalCount);
        Assert.Equal("IT401", paged.Items[0].CourseCode);
        Assert.Equal(19, paged.Items[0].RemainingSeats);

        var detailResp = await _http.GetAsync($"/api/courses/{CourseIT401:D}");
        Assert.Equal(HttpStatusCode.OK, detailResp.StatusCode);
        var detail = await detailResp.Content.ReadFromJsonAsync<CourseDto>(JsonOpts);
        Assert.NotNull(detail);
        Assert.Equal("IT401", detail.CourseCode);

        var missingResp = await _http.GetAsync($"/api/courses/{Guid.NewGuid():D}");
        Assert.Equal(HttpStatusCode.NotFound, missingResp.StatusCode);
    }

    [Fact]
    public async Task TC03_TC05_TC06_TC07_TC08_FullRegistrationAndCancelLifecycle()
    {
        // TC-03: Register Student1 in IT401 (remaining 19 -> 18)
        using var req1 = new HttpRequestMessage(HttpMethod.Post, "/api/registrations")
        {
            Content = JsonContent.Create(new CreateRegistrationRequest(Student1, CourseIT401))
        };
        req1.Headers.Add("Idempotency-Key", "idem-tc03-1");
        req1.Headers.Add(CorrelationConstants.HeaderName, "corr-tc03");

        var createResp = await _http.SendAsync(req1);
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
        Assert.Equal("corr-tc03", createResp.Headers.GetValues(CorrelationConstants.HeaderName).Single());

        var created = await createResp.Content.ReadFromJsonAsync<CreateRegistrationResponse>(JsonOpts);
        Assert.NotNull(created);
        Assert.Equal("Confirmed", created.Status);
        Assert.Equal(18, created.RemainingSeats);
        Assert.Equal(13, created.CapacityVersion);

        // Verify Outbox recorded RegistrationCreated
        Assert.Single(_regStore.OutboxSnapshot);
        Assert.Equal(RegistrationEventTypes.RegistrationCreated, _regStore.OutboxSnapshot[0].EventType);
        Assert.Equal("corr-tc03", _regStore.OutboxSnapshot[0].CorrelationId);

        // Idempotency-Key replay returns same registration without double-reserving seat
        using var reqReplay = new HttpRequestMessage(HttpMethod.Post, "/api/registrations")
        {
            Content = JsonContent.Create(new CreateRegistrationRequest(Student1, CourseIT401))
        };
        reqReplay.Headers.Add("Idempotency-Key", "idem-tc03-1");
        var replayResp = await _http.SendAsync(reqReplay);
        Assert.Equal(HttpStatusCode.Created, replayResp.StatusCode);
        var replayed = await replayResp.Content.ReadFromJsonAsync<CreateRegistrationResponse>(JsonOpts);
        Assert.Equal(created.RegistrationId, replayed!.RegistrationId);
        Assert.Equal(18, replayed.RemainingSeats);

        // TC-05: Duplicate registration with NEW Idempotency-Key -> 409 DUPLICATE_REGISTRATION
        using var reqDup = new HttpRequestMessage(HttpMethod.Post, "/api/registrations")
        {
            Content = JsonContent.Create(new CreateRegistrationRequest(Student1, CourseIT401))
        };
        reqDup.Headers.Add("Idempotency-Key", "idem-tc05-dup");
        var dupResp = await _http.SendAsync(reqDup);
        Assert.Equal(HttpStatusCode.Conflict, dupResp.StatusCode);
        var dupProblem = await dupResp.Content.ReadFromJsonAsync<ApiProblemDetails>(JsonOpts);
        Assert.Equal(ApiErrorCodes.DuplicateRegistration, dupProblem!.Code);

        // TC-08 (active): Student1 has 1 active registration
        var activeResp = await _http.GetFromJsonAsync<StudentRegistrationsResponse>($"/api/students/{Student1:D}/registrations?status=active", JsonOpts);
        Assert.NotNull(activeResp);
        Assert.Single(activeResp.Items);
        Assert.Equal("IT401", activeResp.Items[0].CourseCode);

        // TC-06: Cancel registration -> 200 OK, seat restored (18 -> 19), outbox gets RegistrationCancelled
        var cancelResp = await _http.DeleteAsync($"/api/registrations/{created.RegistrationId:D}");
        Assert.Equal(HttpStatusCode.OK, cancelResp.StatusCode);
        var cancelled = await cancelResp.Content.ReadFromJsonAsync<CancelRegistrationResponse>(JsonOpts);
        Assert.NotNull(cancelled);
        Assert.Equal("Cancelled", cancelled.Status);
        Assert.Equal(19, cancelled.RemainingSeats);
        Assert.Equal(14, cancelled.CapacityVersion);
        Assert.Equal(2, _regStore.OutboxSnapshot.Count);
        Assert.Equal(RegistrationEventTypes.RegistrationCancelled, _regStore.OutboxSnapshot[1].EventType);

        // TC-07: Cancel twice -> idempotent 200 OK, does NOT increment seats twice
        var cancelAgainResp = await _http.DeleteAsync($"/api/registrations/{created.RegistrationId:D}");
        Assert.Equal(HttpStatusCode.OK, cancelAgainResp.StatusCode);
        var cancelledAgain = await cancelAgainResp.Content.ReadFromJsonAsync<CancelRegistrationResponse>(JsonOpts);
        Assert.Equal(19, cancelledAgain!.RemainingSeats);

        // TC-08 (all vs active): active is now empty, all shows the Cancelled record
        var activeAfter = await _http.GetFromJsonAsync<StudentRegistrationsResponse>($"/api/students/{Student1:D}/registrations?status=active", JsonOpts);
        Assert.Empty(activeAfter!.Items);
        var allAfter = await _http.GetFromJsonAsync<StudentRegistrationsResponse>($"/api/students/{Student1:D}/registrations?status=all", JsonOpts);
        Assert.Single(allAfter!.Items);
        Assert.Equal("Cancelled", allAfter.Items[0].Status);

        // Re-registering after Cancelled is allowed by partial unique index!
        var reregResp = await _http.PostAsJsonAsync("/api/registrations", new CreateRegistrationRequest(Student1, CourseIT401));
        Assert.Equal(HttpStatusCode.Created, reregResp.StatusCode);
    }

    [Fact]
    public async Task TC04_RegisterFullCourse_Returns409CourseFull_AndMarksRejected()
    {
        var resp = await _http.PostAsJsonAsync("/api/registrations", new CreateRegistrationRequest(Student2, CourseIT402Full));
        Assert.Equal(HttpStatusCode.Conflict, resp.StatusCode);

        var problem = await resp.Content.ReadFromJsonAsync<ApiProblemDetails>(JsonOpts);
        Assert.NotNull(problem);
        Assert.Equal(ApiErrorCodes.CourseFull, problem.Code);

        var all = await _http.GetFromJsonAsync<StudentRegistrationsResponse>($"/api/students/{Student2:D}/registrations?status=all", JsonOpts);
        Assert.Single(all!.Items);
        Assert.Equal("Rejected", all.Items[0].Status);
        Assert.Empty(_regStore.OutboxSnapshot);
    }

    [Fact]
    public async Task GateG3_ConcurrentLastSeatContention_AllowsExactlyOneWinner()
    {
        // Mục 13.2: IT403 has capacity = 10, registeredCount = 9 (1 seat left).
        // Fire 25 concurrent registration requests from 25 distinct students.
        const int totalRequests = 25;
        var studentIds = Enumerable.Range(0, totalRequests).Select(_ => Guid.NewGuid()).ToList();
        foreach (var id in studentIds)
        {
            _regStore.AddStudent(id);
        }

        using var barrier = new SemaphoreSlim(0, totalRequests);
        var tasks = studentIds.Select(async studentId =>
        {
            await Task.Yield();
            return await _http.PostAsJsonAsync("/api/registrations", new CreateRegistrationRequest(studentId, CourseIT403LastSeat));
        }).ToList();

        var responses = await Task.WhenAll(tasks);

        var createdCount = responses.Count(r => r.StatusCode == HttpStatusCode.Created);
        var conflictCount = responses.Count(r => r.StatusCode == HttpStatusCode.Conflict);

        Assert.Equal(1, createdCount);
        Assert.Equal(totalRequests - 1, conflictCount);

        var course = await _capacityRepo.GetCourseAsync(CourseIT403LastSeat, CancellationToken.None);
        Assert.NotNull(course);
        Assert.Equal(10, course.RegisteredCount);
        Assert.Equal(0, course.RemainingSeats);
        Assert.Single(_regStore.OutboxSnapshot);
    }

    [Fact]
    public async Task GrpcUnavailable_LeavesPending_AndRecoveryWorkerCompletesSaga()
    {
        // Create an isolated factory whose gRPC client fails with Unavailable first, then recovers
        var toggleClient = new ToggleableCapacityClient(_capacityFactory.Services.GetRequiredService<ICourseCapacityRepository>());
        using var flakyRegFactory = new WebApplicationFactory<RegistrationSagaService>()
            .WithWebHostBuilder(builder =>
            {
                builder.ConfigureTestServices(services =>
                {
                    services.RemoveAll<IRegistrationRepository>();
                    services.RemoveAll<IOutboxRepository>();
                    services.RemoveAll<ICapacityGrpcClient>();
                    services.AddSingleton<IRegistrationRepository>(_regStore);
                    services.AddSingleton<IOutboxRepository>(_regStore);
                    services.AddSingleton<ICapacityGrpcClient>(toggleClient);
                });
            });

        using var client = flakyRegFactory.CreateClient();
        toggleClient.IsUnavailable = true;

        var resp = await client.PostAsJsonAsync("/api/registrations", new CreateRegistrationRequest(Student1, CourseIT401));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, resp.StatusCode);

        var problem = await resp.Content.ReadFromJsonAsync<ApiProblemDetails>(JsonOpts);
        Assert.Equal(ApiErrorCodes.CapacityServiceUnavailable, problem!.Code);

        // Registration must still be Pending, not lost and not marked Confirmed falsely
        var all = await _regStore.ListByStudentAsync(Student1, includeAllStatuses: true, CancellationToken.None);
        Assert.Single(all);
        Assert.Equal(RegistrationStatus.Pending, all[0].Status);

        // Seed an older Pending timestamp so RecoveryWorker picks it up after Capacity Service returns
        var staleReg = RegDomain.Rehydrate(
            all[0].Id, all[0].StudentId, all[0].CourseId, RegistrationStatus.Pending,
            all[0].IdempotencyKey, DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(-1));
        _regStore.SeedRegistration(staleReg);
        toggleClient.IsUnavailable = false;

        using var scope = flakyRegFactory.Services.CreateScope();
        var worker = new RegistrationRecoveryWorker(
            flakyRegFactory.Services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new RecoveryOptions { StuckThresholdSeconds = 10, BatchSize = 10 }),
            flakyRegFactory.Services.GetRequiredService<Microsoft.Extensions.Logging.ILogger<RegistrationRecoveryWorker>>());

        var recovered = await worker.RecoverBatchAsync(CancellationToken.None);
        Assert.Equal(1, recovered);

        var after = await _regStore.GetByIdAsync(staleReg.Id, CancellationToken.None);
        Assert.Equal(RegistrationStatus.Confirmed, after!.Status);
        Assert.Single(_regStore.OutboxSnapshot);
    }

    private sealed class TestServerGrpcHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var response = await base.SendAsync(request, ct);
            response.Version = request.Version;
            return response;
        }
    }

    private sealed class ToggleableCapacityClient(ICourseCapacityRepository repo) : ICapacityGrpcClient
    {
        public bool IsUnavailable { get; set; }

        public async Task<PagedCoursesResponse> ListCoursesAsync(int page, int pageSize, string correlationId, CancellationToken ct)
        {
            EnsureAvailable();
            var (items, total) = await repo.ListCoursesAsync(page, pageSize, ct);
            return new PagedCoursesResponse(
                items.Select(c => new CourseDto(c.Id, c.CourseCode, c.CourseName, c.Capacity, c.RegisteredCount, c.RemainingSeats, c.Version)).ToList(),
                page, pageSize, total);
        }

        public async Task<CourseDto?> GetCourseAsync(Guid courseId, string correlationId, CancellationToken ct)
        {
            EnsureAvailable();
            var c = await repo.GetCourseAsync(courseId, ct);
            return c is null ? null : new CourseDto(c.Id, c.CourseCode, c.CourseName, c.Capacity, c.RegisteredCount, c.RemainingSeats, c.Version);
        }

        public Task<CourseCapacity.Contracts.SeatOperationResponse> ReserveSeatAsync(Guid registrationId, Guid courseId, string correlationId, CancellationToken ct)
        {
            EnsureAvailable();
            return repo.ReserveSeatAsync(registrationId, courseId, ct);
        }

        public Task<CourseCapacity.Contracts.SeatOperationResponse> ReleaseSeatAsync(Guid registrationId, Guid courseId, string correlationId, CancellationToken ct)
        {
            EnsureAvailable();
            return repo.ReleaseSeatAsync(registrationId, courseId, ct);
        }

        private void EnsureAvailable()
        {
            if (IsUnavailable)
            {
                throw new RpcException(new Status(StatusCode.Unavailable, "Simulated gRPC outage."));
            }
        }
    }
}

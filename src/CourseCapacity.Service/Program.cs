using CourseCapacity.Service.Grpc;
using CourseCapacity.Service.Persistence;
using Microsoft.AspNetCore.Server.Kestrel.Core;

var builder = WebApplication.CreateBuilder(args);

var grpcPort = builder.Configuration.GetValue<int?>("GRPC_PORT") ?? 8081;
var healthPort = builder.Configuration.GetValue<int?>("HTTP_PORT") ?? 8083;

builder.WebHost.ConfigureKestrel(options =>
{
    // HTTP/2 cleartext (h2c) required for gRPC over internal Docker http:// URLs
    options.ListenAnyIP(grpcPort, o => o.Protocols = HttpProtocols.Http2);
    options.ListenAnyIP(healthPort, o => o.Protocols = HttpProtocols.Http1);
});

builder.Services.Configure<CapacityDatabaseOptions>(
    builder.Configuration.GetSection(CapacityDatabaseOptions.SectionName));
builder.Services.AddScoped<ICourseCapacityRepository, UnimplementedCourseCapacityRepository>();
builder.Services.AddGrpc();

var app = builder.Build();

app.MapGrpcService<CourseCapacityGrpcService>();
app.MapGet("/health/live", () => Results.Ok(new { status = "live", service = "CourseCapacity.Service" }));
app.MapGet("/health/ready", (IConfiguration config) =>
{
    var hasConn = !string.IsNullOrWhiteSpace(config.GetConnectionString("Capacity"));
    return hasConn
        ? Results.Ok(new { status = "ready", service = "CourseCapacity.Service" })
        : Results.Problem("ConnectionStrings:Capacity is not configured.", statusCode: StatusCodes.Status503ServiceUnavailable);
});

app.Run();

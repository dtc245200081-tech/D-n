using CourseCapacity.Service.Grpc;
using CourseCapacity.Service.Persistence;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Npgsql;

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

var capacityConn = builder.Configuration.GetConnectionString("Capacity");
if (!string.IsNullOrWhiteSpace(capacityConn))
{
    builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(capacityConn));
    builder.Services.AddScoped<ICourseCapacityRepository, PostgresCourseCapacityRepository>();
}
else
{
    builder.Services.AddScoped<ICourseCapacityRepository, UnimplementedCourseCapacityRepository>();
}

builder.Services.AddGrpc();

var app = builder.Build();

app.MapGrpcService<CourseCapacityGrpcService>();
app.MapGet("/health/live", () => Results.Ok(new { status = "live", service = "CourseCapacity.Service" }));
app.MapGet("/health/ready", async (IServiceProvider sp, IConfiguration config, CancellationToken ct) =>
{
    var connStr = config.GetConnectionString("Capacity");
    if (string.IsNullOrWhiteSpace(connStr))
    {
        return Results.Problem("ConnectionStrings:Capacity is not configured.", statusCode: StatusCodes.Status503ServiceUnavailable);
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
            return Results.Problem($"Capacity DB readiness check failed: {ex.Message}", statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    return Results.Ok(new { status = "ready", service = "CourseCapacity.Service" });
});

app.Run();

public partial class Program { }

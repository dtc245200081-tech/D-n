using Audit.Worker.Consumers;
using Audit.Worker.Persistence;
using Npgsql;
using Shared.Contracts.Observability;

if (await HealthCheckCli.TryExecuteAsync(args) is { } healthExitCode)
{
    Environment.ExitCode = healthExitCode;
    return;
}

var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<RabbitMqOptions>(
    builder.Configuration.GetSection(RabbitMqOptions.SectionName));

var auditConn = builder.Configuration.GetConnectionString("Audit");
if (!string.IsNullOrWhiteSpace(auditConn))
{
    builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(auditConn));
    builder.Services.AddScoped<IAuditRepository, PostgresAuditRepository>();
    builder.Services.AddHostedService<AuditEventConsumerWorker>();
}
else
{
    builder.Services.AddScoped<IAuditRepository, UnimplementedAuditRepository>();
}

var app = builder.Build();

app.MapGet("/health/live", () => Results.Ok(new { status = "live", service = "Audit.Worker" }));
app.MapGet("/health/ready", async (IServiceProvider sp, IConfiguration config, CancellationToken ct) =>
{
    var connStr = config.GetConnectionString("Audit");
    if (string.IsNullOrWhiteSpace(connStr))
    {
        return Results.Problem("ConnectionStrings:Audit is not configured.", statusCode: StatusCodes.Status503ServiceUnavailable);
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
            app.Logger.LogError(ex, "Service={ServiceName} Operation={Operation} ErrorCode={ErrorCode}", "Audit.Worker", "HealthReady", "DB_UNAVAILABLE");
            return Results.Problem($"Audit DB readiness check failed ({ex.GetType().Name}).", statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    return Results.Ok(new { status = "ready", service = "Audit.Worker" });
});

app.Run();

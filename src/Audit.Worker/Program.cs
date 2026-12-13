using Audit.Worker.Consumers;
using Audit.Worker.Persistence;

var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<RabbitMqOptions>(
    builder.Configuration.GetSection(RabbitMqOptions.SectionName));
builder.Services.AddScoped<IAuditRepository, UnimplementedAuditRepository>();
builder.Services.AddHostedService<AuditEventConsumerWorker>();

var app = builder.Build();

app.MapGet("/health/live", () => Results.Ok(new { status = "live", service = "Audit.Worker" }));
app.MapGet("/health/ready", (IConfiguration config) =>
{
    var hasConn = !string.IsNullOrWhiteSpace(config.GetConnectionString("Audit"));
    return hasConn
        ? Results.Ok(new { status = "ready", service = "Audit.Worker" })
        : Results.Problem("ConnectionStrings:Audit is not configured.", statusCode: StatusCodes.Status503ServiceUnavailable);
});

app.Run();

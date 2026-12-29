using Notification.Service.Consumers;
using Notification.Service.Hubs;
using Shared.Contracts.Observability;
using Shared.Contracts.Realtime;

if (await HealthCheckCli.TryExecuteAsync(args) is { } healthExitCode)
{
    Environment.ExitCode = healthExitCode;
    return;
}

var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<RabbitMqOptions>(
    builder.Configuration.GetSection(RabbitMqOptions.SectionName));

builder.Services.AddGrpcClient<CourseCapacity.Contracts.CourseCapacity.CourseCapacityClient>(o =>
{
    var grpcUrl = builder.Configuration["Services:CapacityGrpc"] ?? "http://localhost:8081";
    o.Address = new Uri(grpcUrl);
});

builder.Services.AddSignalR();
builder.Services.AddHostedService<CourseEventConsumerWorker>();
var allowedOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>();
builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
    {
        if (allowedOrigins is { Length: > 0 })
        {
            policy.WithOrigins(allowedOrigins)
                  .AllowAnyHeader()
                  .AllowAnyMethod()
                  .AllowCredentials();
        }
        else
        {
            policy.SetIsOriginAllowed(_ => true)
                  .AllowAnyHeader()
                  .AllowAnyMethod()
                  .AllowCredentials();
        }
    });
});

var app = builder.Build();

app.UseCors();
app.MapHub<CourseHub>(SignalRContract.HubEndpoint);
app.MapGet("/health/live", () => Results.Ok(new { status = "live", service = "Notification.Service" }));
app.MapGet("/health/ready", (IConfiguration config) =>
{
    var hasHost = !string.IsNullOrWhiteSpace(config["RabbitMQ:Host"]);
    return hasHost
        ? Results.Ok(new { status = "ready", service = "Notification.Service" })
        : Results.Problem("RabbitMQ:Host is not configured.", statusCode: StatusCodes.Status503ServiceUnavailable);
});

app.Run();

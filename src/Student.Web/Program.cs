using Shared.Contracts.Observability;

if (await HealthCheckCli.TryExecuteAsync(args) is { } healthExitCode)
{
    Environment.ExitCode = healthExitCode;
    return;
}

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();

app.UseDefaultFiles();
app.UseStaticFiles();

// Expose runtime URLs from environment/config (never hardcode Docker hostnames in JS)
app.MapGet("/config.json", (IConfiguration config) => Results.Ok(new
{
    registrationApiUrl = config["Services:RegistrationApiPublicUrl"] ?? "http://localhost:8080",
    signalRHubUrl = config["SignalR:PublicUrl"] ?? "http://localhost:8082/hubs/courses"
}));

app.MapGet("/health/live", () => Results.Ok(new { status = "live", service = "Student.Web" }));

app.Run();

namespace Student.Web
{
    public sealed class StudentWebMarker;
}

using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Shared.Contracts.Observability;
using Xunit;

namespace IntegrationTests;

public sealed class Stage6HardeningTests
{
    [Fact]
    public async Task HealthCheckCli_ReturnsNull_WhenFlagNotProvided()
    {
        var result = await HealthCheckCli.TryExecuteAsync([]);
        Assert.Null(result);

        var otherArgs = await HealthCheckCli.TryExecuteAsync(["--urls", "http://localhost:8080"]);
        Assert.Null(otherArgs);
    }

    [Fact]
    public async Task HealthCheckCli_ReturnsNonZero_ForInvalidOrUnreachableTarget()
    {
        var invalidUri = await HealthCheckCli.TryExecuteAsync(["--healthcheck", "not-a-valid-uri"]);
        Assert.Equal(1, invalidUri);

        // Bind and immediately close an ephemeral TCP port so connection is refused quickly
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        var unreachable = await HealthCheckCli.TryExecuteAsync(["--healthcheck", $"http://127.0.0.1:{port}/health/live"]);
        Assert.Equal(1, unreachable);
    }

    [Fact]
    public async Task HealthCheckCli_ReturnsZero_WhenEndpointRespondsOk()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        app.MapGet("/health/live", () => Results.Ok(new { status = "live" }));
        await app.StartAsync();

        var address = app.Urls.First();
        var result = await HealthCheckCli.TryExecuteAsync(["--healthcheck", $"{address}/health/live"]);
        Assert.Equal(0, result);
    }

    [Fact]
    public void DockerPackagingFiles_ExistForAllFiveServices_AndComposeHasNoLatestTag()
    {
        var root = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "..", "..", "..", "..", ".."));

        string[] requiredFiles =
        [
            ".dockerignore",
            "docker-compose.yml",
            "scripts/verify-stage6.ps1",
            "src/Registration.Api/Dockerfile",
            "src/CourseCapacity.Service/Dockerfile",
            "src/Notification.Service/Dockerfile",
            "src/Audit.Worker/Dockerfile",
            "src/Student.Web/Dockerfile"
        ];

        foreach (var relPath in requiredFiles)
        {
            var fullPath = Path.Combine(root, relPath.Replace('/', Path.DirectorySeparatorChar));
            Assert.True(File.Exists(fullPath), $"Missing Stage 6 artifact: {relPath}");
        }

        var compose = File.ReadAllText(Path.Combine(root, "docker-compose.yml"));
        Assert.DoesNotContain(":latest", compose, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("healthcheck:", compose, StringComparison.Ordinal);
        Assert.Contains("backend:", compose, StringComparison.Ordinal);
    }
}

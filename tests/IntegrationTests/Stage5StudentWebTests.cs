using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Student.Web;
using Xunit;

namespace IntegrationTests;

public sealed class Stage5StudentWebTests
{
    [Fact]
    public async Task StudentWeb_ServesRuntimeConfig_StaticAssets_AndSignalRClient()
    {
        var webRoot = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "..", "..", "..", "..", "..", "src", "Student.Web", "wwwroot"));

        using var factory = new WebApplicationFactory<StudentWebMarker>()
            .WithWebHostBuilder(builder =>
            {
                builder.UseContentRoot(Path.GetDirectoryName(webRoot)!);
                builder.UseWebRoot(webRoot);
                builder.ConfigureAppConfiguration((_, config) =>
                {
                    config.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["Services:RegistrationApiPublicUrl"] = "http://localhost:18080",
                        ["SignalR:PublicUrl"] = "http://localhost:18082/hubs/courses"
                    });
                });
            });

        using var client = factory.CreateClient();

        // /config.json exposes runtime API & SignalR URLs
        var cfgResp = await client.GetAsync("/config.json");
        Assert.Equal(HttpStatusCode.OK, cfgResp.StatusCode);
        using var cfgDoc = JsonDocument.Parse(await cfgResp.Content.ReadAsStringAsync());
        Assert.Equal("http://localhost:18080", cfgDoc.RootElement.GetProperty("registrationApiUrl").GetString());
        Assert.Equal("http://localhost:18082/hubs/courses", cfgDoc.RootElement.GetProperty("signalRHubUrl").GetString());

        // /health/live
        var liveResp = await client.GetAsync("/health/live");
        Assert.Equal(HttpStatusCode.OK, liveResp.StatusCode);

        // index.html, styles.css, app.js, and vendored @microsoft/signalr bundle
        var indexHtml = await client.GetStringAsync("/");
        Assert.Contains("/lib/signalr/signalr.min.js", indexHtml);
        Assert.Contains("11111111-1111-4111-8111-111111111111", indexHtml);
        Assert.Contains("Học phần của tôi", indexHtml);

        var signalrJs = await client.GetAsync("/lib/signalr/signalr.min.js");
        Assert.Equal(HttpStatusCode.OK, signalrJs.StatusCode);

        var appJs = await client.GetStringAsync("/app.js");
        Assert.Contains("shouldApplyCourseUpdate", appJs);
        Assert.Contains("Idempotency-Key", appJs);
        Assert.Contains("X-Correlation-ID", appJs);
        Assert.Contains("onreconnected", appJs);

        var stylesCss = await client.GetAsync("/styles.css");
        Assert.Equal(HttpStatusCode.OK, stylesCss.StatusCode);
    }
}

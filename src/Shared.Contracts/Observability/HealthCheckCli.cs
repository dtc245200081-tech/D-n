namespace Shared.Contracts.Observability;

public static class HealthCheckCli
{
    /// <summary>
    /// Executes an HTTP health probe when invoked with "--healthcheck &lt;url&gt;" inside containers.
    /// Returns null when the process should boot normally.
    /// </summary>
    public static async Task<int?> TryExecuteAsync(string[] args)
    {
        if (args.Length < 2 || !string.Equals(args[0], "--healthcheck", StringComparison.Ordinal))
        {
            return null;
        }

        if (!Uri.TryCreate(args[1], UriKind.Absolute, out var uri))
        {
            return 1;
        }

        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(4) };
            using var response = await http.GetAsync(uri);
            return response.IsSuccessStatusCode ? 0 : 1;
        }
        catch
        {
            return 1;
        }
    }
}

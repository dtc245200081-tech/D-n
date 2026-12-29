using Grpc.Core;
using Microsoft.Extensions.Options;
using Registration.Api.Domain;

namespace Registration.Api.Application;

public sealed class RecoveryOptions
{
    public const string SectionName = "Recovery";
    public bool Enabled { get; set; } = true;
    public int PollIntervalSeconds { get; set; } = 10;
    public int StuckThresholdSeconds { get; set; } = 15;
    public int BatchSize { get; set; } = 20;
}

public sealed class RegistrationRecoveryWorker(
    IServiceScopeFactory scopeFactory,
    IOptions<RecoveryOptions> options,
    ILogger<RegistrationRecoveryWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var opts = options.Value;
        if (!opts.Enabled)
        {
            logger.LogInformation("RegistrationRecoveryWorker is disabled via configuration.");
            return;
        }

        var interval = TimeSpan.FromSeconds(Math.Max(1, opts.PollIntervalSeconds));
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RecoverBatchAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "RegistrationRecoveryWorker iteration failed; will retry on next interval.");
            }

            await Task.Delay(interval, stoppingToken);
        }
    }

    public async Task<int> RecoverBatchAsync(CancellationToken ct)
    {
        var opts = options.Value;
        using var scope = scopeFactory.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<IRegistrationRepository>();
        var saga = scope.ServiceProvider.GetRequiredService<IRegistrationSagaService>();

        var updatedBefore = DateTimeOffset.UtcNow.AddSeconds(-Math.Max(1, opts.StuckThresholdSeconds));
        var stuck = await repository.GetStuckRegistrationsAsync(updatedBefore, Math.Max(1, opts.BatchSize), ct);
        if (stuck.Count == 0)
        {
            return 0;
        }

        var recovered = 0;
        foreach (var reg in stuck)
        {
            var correlationId = $"recovery-{reg.Id:N}";
            try
            {
                if (reg.Status == RegistrationStatus.Pending)
                {
                    await saga.ReserveAndCompleteAsync(reg, correlationId, ct);
                    recovered++;
                }
                else if (reg.Status == RegistrationStatus.Cancelling)
                {
                    var outcome = await saga.ReleaseAndCompleteAsync(reg, correlationId, ct);
                    if (outcome.Succeeded)
                    {
                        recovered++;
                    }
                }
            }
            catch (RpcException ex)
            {
                logger.LogWarning(
                    ex,
                    "Service={ServiceName} Operation={Operation} CorrelationId={CorrelationId} RegistrationId={RegistrationId} CourseId={CourseId} ErrorCode={ErrorCode} Status={Status}",
                    "Registration.Api", "RecoverRegistration", correlationId, reg.Id, reg.CourseId, "CAPACITY_SERVICE_UNAVAILABLE", reg.Status);
            }
        }

        return recovered;
    }
}

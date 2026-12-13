namespace Shared.Contracts.Observability;

public static class CorrelationConstants
{
    public const string HeaderName = "X-Correlation-ID";
    public const string GrpcMetadataKey = "x-correlation-id";
}

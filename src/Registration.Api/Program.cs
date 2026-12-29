using Microsoft.Extensions.Options;
using Npgsql;
using Registration.Api.Application;
using Registration.Api.Endpoints;
using Registration.Api.Infrastructure;
using Registration.Api.Messaging;
using Shared.Contracts.Observability;

if (await HealthCheckCli.TryExecuteAsync(args) is { } healthExitCode)
{
    Environment.ExitCode = healthExitCode;
    return;
}

var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<CapacityServiceOptions>(
    builder.Configuration.GetSection(CapacityServiceOptions.SectionName));
builder.Services.Configure<OutboxOptions>(
    builder.Configuration.GetSection(OutboxOptions.SectionName));
builder.Services.Configure<RabbitMqOptions>(
    builder.Configuration.GetSection(RabbitMqOptions.SectionName));
builder.Services.Configure<RecoveryOptions>(
    builder.Configuration.GetSection(RecoveryOptions.SectionName));

builder.Services.AddGrpcClient<CourseCapacity.Contracts.CourseCapacity.CourseCapacityClient>((sp, o) =>
{
    var opts = sp.GetRequiredService<IOptions<CapacityServiceOptions>>().Value;
    o.Address = new Uri(opts.CapacityGrpc);
});

builder.Services.AddScoped<ICapacityGrpcClient, CapacityGrpcClient>();
builder.Services.AddScoped<IRegistrationSagaService, RegistrationSagaService>();
builder.Services.AddSingleton<IRabbitMqEventPublisher, RabbitMqEventPublisher>();

var regConn = builder.Configuration.GetConnectionString("Registration");
if (!string.IsNullOrWhiteSpace(regConn))
{
    builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(regConn));
    builder.Services.AddScoped<IRegistrationRepository, PostgresRegistrationRepository>();
    builder.Services.AddScoped<IOutboxRepository, PostgresOutboxRepository>();
    builder.Services.AddHostedService<RegistrationRecoveryWorker>();
    builder.Services.AddHostedService<OutboxPublisherWorker>();
}
else
{
    builder.Services.AddScoped<IRegistrationRepository, UnimplementedRegistrationRepository>();
    builder.Services.AddScoped<IOutboxRepository, UnimplementedOutboxRepository>();
}
builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy => policy
        .AllowAnyOrigin()
        .AllowAnyHeader()
        .AllowAnyMethod()
        .WithExposedHeaders(CorrelationConstants.HeaderName));
});

var app = builder.Build();

app.UseCors();

// Propagate or generate X-Correlation-ID across requests
app.Use(async (context, next) =>
{
    var correlationId = context.Request.Headers[CorrelationConstants.HeaderName].FirstOrDefault();
    if (string.IsNullOrWhiteSpace(correlationId))
    {
        correlationId = Guid.NewGuid().ToString("D");
    }

    context.Items[CorrelationConstants.HeaderName] = correlationId;
    context.Response.Headers[CorrelationConstants.HeaderName] = correlationId;
    await next();
});

app.MapRegistrationApi();
app.Run();

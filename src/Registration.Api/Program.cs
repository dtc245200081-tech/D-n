using Microsoft.Extensions.Options;
using Registration.Api.Application;
using Registration.Api.Endpoints;
using Registration.Api.Infrastructure;
using Registration.Api.Messaging;
using Shared.Contracts.Observability;

var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<CapacityServiceOptions>(
    builder.Configuration.GetSection(CapacityServiceOptions.SectionName));
builder.Services.Configure<OutboxOptions>(
    builder.Configuration.GetSection(OutboxOptions.SectionName));
builder.Services.Configure<RabbitMqOptions>(
    builder.Configuration.GetSection(RabbitMqOptions.SectionName));

builder.Services.AddGrpcClient<CourseCapacity.Contracts.CourseCapacity.CourseCapacityClient>((sp, o) =>
{
    var opts = sp.GetRequiredService<IOptions<CapacityServiceOptions>>().Value;
    o.Address = new Uri(opts.CapacityGrpc);
});

builder.Services.AddScoped<ICapacityGrpcClient, CapacityGrpcClient>();
builder.Services.AddScoped<IRegistrationRepository, UnimplementedRegistrationRepository>();
builder.Services.AddScoped<IOutboxRepository, UnimplementedOutboxRepository>();
builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy => policy.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod());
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

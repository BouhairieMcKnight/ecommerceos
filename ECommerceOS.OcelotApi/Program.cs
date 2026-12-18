using ECommerceOS.OcelotApi;
using ECommerceOS.ServiceDefaults;
using ECommerceOS.Shared.Auth;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Ocelot.DependencyInjection;
using Ocelot.Middleware;

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();
builder.AddGatewayRateLimiting();

builder.Configuration
    .SetBasePath(builder.Environment.ContentRootPath)
    .AddJsonFile("ocelot.json", optional: false, reloadOnChange: true)
    .AddEnvironmentVariables();
builder.Configuration.UseAspireServiceAddresses();

builder.AddCognitoAuthentication();
builder.Services.AddOcelot(builder.Configuration);

var app = builder.Build();

// First: behind the load balancer the client IP comes from X-Forwarded-For.
app.UseForwardedHeaders();

// Ocelot answers every request it has no route for (404) before mapped endpoints run,
// so the liveness probe used by the load balancer is served as middleware in front of it.
app.UseHealthChecks("/alive", new HealthCheckOptions { Predicate = r => r.Tags.Contains("live") });

app.UseAuthentication();
app.UseAuthorization();
// Per-IP limits, before Ocelot forwards anything.
app.UseRateLimiter();
app.MapDefaultEndpoints();

await app.UseOcelot();
await app.RunAsync();

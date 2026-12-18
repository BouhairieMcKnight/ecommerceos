using ECommerceOS.OrderService.Application;
using ECommerceOS.OrderService.Infrastructure;
using ECommerceOS.OrderService.Presentation.Order;
using ECommerceOS.ServiceDefaults;
using ECommerceOS.Shared.Auth;

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();
builder.AddServiceRateLimiting();
builder.Configuration.AddEnvironmentVariables();
builder.AddCognitoAuthentication();
builder.Services.AddProblemDetails();
builder.Services.AddOpenApi();
builder.Services.AddApplication();
builder.AddInfrastructure();

var app = builder.Build();

// First: the client IP must be known before rate limiting and logging use it.
app.UseForwardedHeaders();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.UseHttpsRedirection();
app.UseAuthentication();
app.UseRateLimiter();
app.UseAuthorization();
app.MapOrderGroupEndpoints();
app.MapDefaultEndpoints();

app.Run();

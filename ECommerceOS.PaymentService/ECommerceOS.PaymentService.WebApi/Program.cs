using ECommerceOS.PaymentService.Application;
using ECommerceOS.PaymentService.Infrastructure;
using ECommerceOS.PaymentService.Presentation;
using ECommerceOS.PaymentService.Presentation.GrpcServices;
using ECommerceOS.PaymentService.Presentation.Payment;
using ECommerceOS.PaymentService.Presentation.Seller;
using ECommerceOS.PaymentService.Presentation.StripePayment;
using ECommerceOS.PaymentService.Presentation.Transaction;
using ECommerceOS.ServiceDefaults;
using ECommerceOS.Shared.Auth;

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();
builder.AddServiceRateLimiting();
builder.Configuration.AddEnvironmentVariables();

builder.AddCognitoAuthentication();
builder.Services.AddProblemDetails();
builder.Services.AddGrpc(o =>
{
    o.EnableDetailedErrors = true;
});

builder.Services.AddExceptionHandler<GlobalExceptionHandler>();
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

app.UseExceptionHandler();
app.UseAuthentication();
app.UseRateLimiter();
app.UseAuthorization();
app.UseHttpsRedirection();
app.MapGrpcService<CheckoutService>();
app.MapTransactionsGroup();
app.MapPaymentsGroup();
app.MapStripeGroup();
app.MapSellerGroup();
app.MapDefaultEndpoints();

app.Run();

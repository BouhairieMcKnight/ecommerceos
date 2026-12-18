using ECommerceOS.CatalogService.Application;
using ECommerceOS.CatalogService.Infrastructure;
using ECommerceOS.CatalogService.Infrastructure.Persistence.Data;
using ECommerceOS.CatalogService.Presentation;
using ECommerceOS.CatalogService.Presentation.Categories;
using ECommerceOS.CatalogService.Presentation.Carts;
using ECommerceOS.CatalogService.Presentation.GrpcServices;
using ECommerceOS.CatalogService.Presentation.Product;
using ECommerceOS.ServiceDefaults;
using ECommerceOS.Shared.Auth;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();
builder.AddServiceRateLimiting();
builder.Configuration.AddEnvironmentVariables();

builder.AddCognitoAuthentication();
builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<GlobalExceptionHandler>();

builder.Services.AddOpenApi();
builder.Services.AddApplication();
builder.AddInfrastructure();
builder.Services.AddGrpc();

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
app.UseSession();
app.UseHttpsRedirection();
app.MapGrpcService<InventoryReserveService>();
app.MapProductsGroup();
app.MapCartGroup();
app.MapCategoriesGroup();
app.MapDefaultEndpoints();

app.Run();

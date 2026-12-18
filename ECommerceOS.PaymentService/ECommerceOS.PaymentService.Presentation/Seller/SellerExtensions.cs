using ECommerceOS.Shared.Auth;
using ECommerceOS.Shared.RateLimiting;
using ECommerceOS.PaymentService.Application.Sellers.Command.CreateSellerDashboardLink;
using ECommerceOS.PaymentService.Application.Sellers.Command.OnboardSeller;
using ECommerceOS.PaymentService.Application.Sellers.Command.RefreshSellerAccount;
using ECommerceOS.PaymentService.Application.Sellers.Query.GetSellerAccount;
using ECommerceOS.PaymentService.Application.Sellers.Query.GetSellerBalance;
using ECommerceOS.PaymentService.Application.Sellers.Query.GetSellerSettlements;
using ECommerceOS.PaymentService.Presentation.Http;

namespace ECommerceOS.PaymentService.Presentation.Seller;

/// <summary>
/// Seller payouts (Stripe Connect Express):
/// <c>POST /seller/onboard</c> → Seller role and hosted onboarding link,
/// <c>POST /seller/account/refresh</c> → re-read status after onboarding,
/// <c>GET /seller/account</c>, <c>GET /seller/balance</c>, <c>GET /seller/settlements</c>,
/// <c>POST /seller/dashboard-link</c> → hosted payouts dashboard.
/// </summary>
public static class SellerExtensions
{
    private const string RoutePrefix = "/seller";

    public static RouteGroupBuilder MapSellerGroup(this WebApplication app)
    {
        // Onboarding is how a customer becomes a seller, so it needs an account but not the role.
        app.MapPost($"{RoutePrefix}/onboard", OnboardAsync)
            .RequireAuthorization()
            .RequireRateLimiting(RateLimitPolicies.Payments);

        var group = app.MapGroup(RoutePrefix)
            .RequireAuthorization(policy => policy.RequireRole(Roles.Seller, Roles.Admin));

        group.MapPost("/account/refresh", RefreshAsync).RequireRateLimiting(RateLimitPolicies.Payments);
        group.MapGet("/account", GetAccountAsync);
        group.MapPost("/dashboard-link", DashboardLinkAsync).RequireRateLimiting(RateLimitPolicies.Payments);
        group.MapGet("/balance", GetBalanceAsync);
        group.MapGet("/settlements", GetSettlementsAsync);

        return group;
    }

    public sealed record OnboardSellerRequest(string? Email, string? Country);

    private static async Task<IResult> OnboardAsync(
        HttpContext httpContext,
        [FromBody] OnboardSellerRequest? request,
        [FromServices] ISender sender,
        CancellationToken cancellationToken)
    {
        var command = new OnboardSellerCommand(httpContext.GetUserId(), request?.Email, request?.Country);
        var result = await sender.Send(command, cancellationToken);

        return result.IsSuccess ? Results.Ok(result.Value) : result.ToProblemDetails();
    }

    private static async Task<IResult> RefreshAsync(
        HttpContext httpContext,
        [FromServices] ISender sender,
        CancellationToken cancellationToken)
    {
        var result = await sender.Send(new RefreshSellerAccountCommand(httpContext.GetUserId()), cancellationToken);
        return result.IsSuccess ? Results.Ok(result.Value) : result.ToProblemDetails();
    }

    private static async Task<IResult> GetAccountAsync(
        HttpContext httpContext,
        [FromServices] ISender sender,
        CancellationToken cancellationToken)
    {
        var result = await sender.Send(new GetSellerAccountQuery(httpContext.GetUserId()), cancellationToken);
        return result.IsSuccess ? Results.Ok(result.Value) : result.ToProblemDetails();
    }

    private static async Task<IResult> DashboardLinkAsync(
        HttpContext httpContext,
        [FromServices] ISender sender,
        CancellationToken cancellationToken)
    {
        var result = await sender.Send(new CreateSellerDashboardLinkCommand(httpContext.GetUserId()), cancellationToken);
        return result.IsSuccess ? Results.Ok(new { Url = result.Value }) : result.ToProblemDetails();
    }

    private static async Task<IResult> GetBalanceAsync(
        HttpContext httpContext,
        [FromServices] ISender sender,
        CancellationToken cancellationToken)
    {
        var result = await sender.Send(new GetSellerBalanceQuery(httpContext.GetUserId()), cancellationToken);
        return result.IsSuccess ? Results.Ok(result.Value) : result.ToProblemDetails();
    }

    private static async Task<IResult> GetSettlementsAsync(
        HttpContext httpContext,
        [FromServices] ISender sender,
        CancellationToken cancellationToken,
        [FromQuery] int pageNumber = 1,
        [FromQuery] int pageSize = 20)
    {
        var query = new GetSellerSettlementsQuery(httpContext.GetUserId(), pageNumber, pageSize);
        var result = await sender.Send(query, cancellationToken);
        return result.IsSuccess ? Results.Ok(result.Value) : result.ToProblemDetails();
    }
}

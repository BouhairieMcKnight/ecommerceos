using ECommerceOS.Shared.Auth;
using Microsoft.AspNetCore.Builder;
using ECommerceOS.Shared.RateLimiting;
using ECommerceOS.PaymentService.Application.Transactions.Command.RefundTransaction;
using ECommerceOS.PaymentService.Presentation.Http;

namespace ECommerceOS.PaymentService.Presentation.Transaction.Refund;

/// <summary>
/// <c>POST /transaction/{id}/refund</c> with an <c>X-Idempotency-Key</c> header.
/// Body: <c>{ "productIds": [...] }</c> to refund items, <c>{ "amount": 1250 }</c> (cents) for a partial refund,
/// or <c>{}</c> for everything the caller may refund. Sellers refund their own items; admins refund anything.
/// </summary>
public static class Endpoint
{
    private const string Route = "/{id:guid}/refund";

    public sealed record RefundRequest(IReadOnlyCollection<Guid>? ProductIds, long? Amount, string? Reason);

    public static RouteHandlerBuilder MapRefundEndpoint(this RouteGroupBuilder groupBuilder)
    {
        return groupBuilder.MapPost(Route, HandleAsync).RequireRateLimiting(RateLimitPolicies.Payments).RequireAuthorization();
    }

    private static async Task<IResult> HandleAsync(
        HttpContext httpContext,
        [FromRoute] Guid id,
        [FromHeader(Name = "X-Idempotency-Key")] string requestKey,
        [FromBody] RefundRequest request,
        [FromServices] ISender sender,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(requestKey, out var idempotencyKey))
        {
            return Results.BadRequest();
        }

        var role = httpContext.User.IsInRole(Roles.Admin) ? RefundRequesterRole.Admin
            : httpContext.User.IsInRole(Roles.Seller) ? RefundRequesterRole.Seller
            : RefundRequesterRole.Customer;

        var command = new RefundTransactionCommand
        {
            IdempotentCommandId = idempotencyKey,
            TransactionId = new TransactionId(id),
            RequestedBy = httpContext.GetUserId(),
            RequesterRole = role,
            ProductIds = request.ProductIds?.Select(p => new ProductId(p)).ToList(),
            Amount = request.Amount,
            Reason = string.IsNullOrWhiteSpace(request.Reason) ? "requested_by_customer" : request.Reason
        };

        var result = await sender.Send(command, cancellationToken);
        return result.IsSuccess ? Results.Ok(result.Value) : result.ToProblemDetails();
    }
}

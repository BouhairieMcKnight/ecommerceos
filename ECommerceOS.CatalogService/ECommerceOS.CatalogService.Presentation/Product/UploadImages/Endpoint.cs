using Microsoft.AspNetCore.Builder;
using ECommerceOS.Shared.Auth;
using ECommerceOS.Shared.RateLimiting;
using ECommerceOS.CatalogService.Application.Products.Command.UploadProductImages;
using ECommerceOS.Shared.Result;

namespace ECommerceOS.CatalogService.Presentation.Product.UploadImages;

public static class Endpoint
{
    private const string Route = "upload-images";

    public static RouteHandlerBuilder MapPutImagesEndpoint(this RouteGroupBuilder groupBuilder)
    {
        return groupBuilder.MapPut(Route, HandleAsync)
            .RequireAuthorization(policy => policy.RequireRole(Roles.Seller, Roles.Admin))
            // Form posts need this unless antiforgery is set up. Requests carry a bearer token, not a cookie.
            .DisableAntiforgery()
            .RequireRateLimiting(RateLimitPolicies.Uploads);
    }
    
    private static async Task<IResult> HandleAsync(
        HttpContext httpContext,
        [FromHeader(Name = "X-Idempotency-Key")] string requestId,
        [FromForm] Guid productId,
        IFormCollection form,
        [FromServices] ISender sender,
        CancellationToken cancellationToken = default)
    {
        if (!Guid.TryParse(requestId, out Guid idempotencyId) || form.Files.Count == 0)
        {
            return Results.BadRequest();
        }

        var command = new UploadProductImagesCommand(
            IdempotentCommandId: idempotencyId,
            Files: form.Files,
            ImageNames: form["imageNames"].OfType<string>().ToList(),
            ProductId: new ProductId(productId),
            UserId: httpContext.GetUserId(),
            IsAdmin: httpContext.User.IsInRole(Roles.Admin)
        );
        
        var result = await sender.Send(command, cancellationToken);

        return result.IsSuccess ? Results.NoContent() : result.ToProblemDetails();
    }
}

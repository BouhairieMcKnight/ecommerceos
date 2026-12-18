using ECommerceOS.CheckoutService;
using Grpc.Net.ClientFactory;

namespace ECommerceOS.CatalogService.Infrastructure.External;

public class CheckoutCartService(GrpcClientFactory factory) : ICheckoutCartService
{
    public async Task<Result<string>> StartCheckoutAsync(
        Guid requestId,
        UserId customerId,
        List<CheckoutRequestModel> items,
        CancellationToken cancellationToken = default)
    {
        if (items.Count == 0)
        {
            return Result<string>.Failure(ProductErrors.NotValidProduct);
        }

        var client = factory.CreateClient<Checkout.CheckoutClient>("checkout");

        var request = new GetCheckoutRequest
        {
            IdempotentId = requestId.ToString(),
            UserId = customerId.Value.ToString(),
            Items = { items }
        };

        var response = await client.GetCheckoutSessionAsync(request, cancellationToken: cancellationToken);

        // Protobuf strings are never null: a failed checkout has an empty secret and an error.
        return string.IsNullOrEmpty(response.ClientSecret) ?
            Result<string>.Failure(ProductErrors.OperationConflict("Checkout.Failed",
                string.IsNullOrEmpty(response.Error) ? "Checkout could not be started" : response.Error)) :
            Result<string>.Success(response.ClientSecret);
    }
}
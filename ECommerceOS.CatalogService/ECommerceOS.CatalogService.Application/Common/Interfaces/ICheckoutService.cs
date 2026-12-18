using ECommerceOS.CheckoutService;

namespace ECommerceOS.CatalogService.Application.Common.Interfaces;

public interface ICheckoutCartService
{
    /// <param name="requestId">The same id always gives the same checkout session.</param>
    Task<Result<string>> StartCheckoutAsync(Guid requestId, UserId customerId, List<CheckoutRequestModel> items,
        CancellationToken cancellationToken = new());
}
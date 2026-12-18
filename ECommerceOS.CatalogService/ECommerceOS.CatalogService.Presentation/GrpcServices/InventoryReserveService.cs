using ECommerceOS.CatalogService.Application.Products.Command.ReserveInventory;
using ECommerceOS.ReservationService;
using Grpc.Core;

namespace ECommerceOS.CatalogService.Presentation.GrpcServices;

public class InventoryReserveService(IMediator mediator) : Reserve.ReserveBase
{
    public override async Task<ReservationResponse> ReserveInventory(
        ReserveInventoryRequest request,
        ServerCallContext context)
    {
        // The same product can be on several cart lines.
        var products = request.Items
            .GroupBy(item => new ProductId(Guid.Parse(item.ProductId)))
            .ToDictionary(group => group.Key, group => group.Sum(item => item.Quantity));

        var command = new ReserveInventoryCommand
        {
            OrderId = new OrderId(Guid.Parse(request.OrderId)),
            ReserveProducts = products
        };
        
        var result = await mediator.Send(command, context.CancellationToken);

        var response = new ReservationResponse
        {
            Error = result.IsSuccess ? "" : result.Error!.Description,
        };

        return response;
    }
}
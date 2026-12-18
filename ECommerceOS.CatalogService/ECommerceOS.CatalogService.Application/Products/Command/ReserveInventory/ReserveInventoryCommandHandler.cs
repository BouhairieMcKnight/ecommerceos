namespace ECommerceOS.CatalogService.Application.Products.Command.ReserveInventory;

public class ReserveInventoryCommandHandler(IInventoryReservations reservations)
    : ICommandHandler<ReserveInventoryCommand>
{
    public Task<Result> Handle(ReserveInventoryCommand request, CancellationToken cancellationToken) =>
        reservations.ReserveAsync(request.OrderId, request.ReserveProducts, cancellationToken);
}

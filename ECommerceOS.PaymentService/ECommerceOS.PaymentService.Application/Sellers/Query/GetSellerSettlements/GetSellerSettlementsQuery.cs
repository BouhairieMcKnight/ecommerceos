namespace ECommerceOS.PaymentService.Application.Sellers.Query.GetSellerSettlements;

/// <summary>The seller's earnings, one row per sale: gross, platform fee, net, refunds and transfer state.</summary>
public sealed record GetSellerSettlementsQuery(UserId? SellerId, int PageNumber = 1, int PageSize = 20)
    : IQuery<PaginatedList<SellerSettlementResponse>>;

public sealed record SellerSettlementResponse(
    Guid SettlementId,
    Guid TransactionId,
    string Currency,
    long GrossAmount,
    long PlatformFee,
    long NetAmount,
    long AmountReversed,
    string Status,
    string? TransferId,
    DateTimeOffset? TransferredOn);

public sealed class GetSellerSettlementsQueryValidator : AbstractValidator<GetSellerSettlementsQuery>
{
    public GetSellerSettlementsQueryValidator()
    {
        RuleFor(q => q.SellerId).NotNull();
        RuleFor(q => q.PageNumber).GreaterThan(0);
        RuleFor(q => q.PageSize).InclusiveBetween(1, 100);
    }
}

public sealed class GetSellerSettlementsQueryHandler(ITransactionRepository transactionRepository)
    : IQueryHandler<GetSellerSettlementsQuery, PaginatedList<SellerSettlementResponse>>
{
    public async Task<Result<PaginatedList<SellerSettlementResponse>>> Handle(
        GetSellerSettlementsQuery request,
        CancellationToken cancellationToken)
    {
        var query = transactionRepository.QuerySettlementsBySeller(request.SellerId!)
            .Select(s => new SellerSettlementResponse(
                s.Id,
                s.TransactionId.Value,
                s.Currency,
                s.GrossAmount,
                s.PlatformFee,
                s.NetAmount,
                s.AmountReversed,
                s.Status.ToString(),
                s.TransferId,
                s.TransferredOn));

        var page = await PaginatedList<SellerSettlementResponse>.CreateAsync(
            query, request.PageNumber, request.PageSize, cancellationToken);

        return Result<PaginatedList<SellerSettlementResponse>>.Success(page);
    }
}

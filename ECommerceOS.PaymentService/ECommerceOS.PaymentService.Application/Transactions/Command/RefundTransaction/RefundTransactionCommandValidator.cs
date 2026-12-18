namespace ECommerceOS.PaymentService.Application.Transactions.Command.RefundTransaction;

public sealed class RefundTransactionCommandValidator : AbstractValidator<RefundTransactionCommand>
{
    public RefundTransactionCommandValidator()
    {
        RuleFor(c => c.RequestedBy)
            .NotNull()
            .WithMessage("User cannot be null");

        RuleFor(c => c.Amount)
            .GreaterThan(0)
            .When(c => c.Amount is not null)
            .WithMessage("Refund amount must be greater than zero");

        RuleFor(c => c)
            .Must(c => c.Amount is null || c.ProductIds is null || c.ProductIds.Count == 0)
            .WithMessage("Give either product ids or an amount, not both");

        RuleFor(c => c.Reason)
            .MaximumLength(256);
    }
}

namespace ECommerceOS.PaymentService.Application.Common.Interfaces;

public interface IPaymentService
{
    Task<Result> DeletePaymentAsync(PaymentId paymentId, CancellationToken cancellationToken = default);

    Task<Result<string>> RegisterPaymentMethodAsync(
        UserId userId, string paymentMethod, CancellationToken cancellationToken = default);
}
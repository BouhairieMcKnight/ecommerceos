namespace ECommerceOS.PaymentService.Application.Common.Interfaces;

/// <summary>The accounts people sign in with (Amazon Cognito).</summary>
public interface IUserDirectory
{
    Task<UserContact> GetContactAsync(UserId userId, CancellationToken cancellationToken = default);

    /// <summary>Gives the user the Seller role. It is in their tokens from the next refresh. Safe to repeat.</summary>
    Task AddToSellersAsync(UserId userId, CancellationToken cancellationToken = default);
}

public sealed record UserContact(string Email, string? Name);

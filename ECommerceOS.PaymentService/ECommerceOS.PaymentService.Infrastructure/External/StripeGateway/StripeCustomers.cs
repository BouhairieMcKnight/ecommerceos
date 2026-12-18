namespace ECommerceOS.PaymentService.Infrastructure.External.StripeGateway;

/// <summary>Maps each user to a Stripe customer, created the first time one is needed.</summary>
public class StripeCustomers(CustomerService customerService, PaymentDbContext dbContext, IUserDirectory users)
{
    public async Task<string> GetOrCreateAsync(UserId userId, CancellationToken cancellationToken = default)
    {
        var existing = await dbContext.StripeAccounts
            .AsNoTracking()
            .Where(a => a.UserId == userId)
            .Select(a => a.AccountId)
            .FirstOrDefaultAsync(cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        var contact = await users.GetContactAsync(userId, cancellationToken);
        var customer = await customerService.CreateAsync(
            new CustomerCreateOptions
            {
                Email = contact.Email,
                Name = contact.Name,
                Metadata = new Dictionary<string, string> { ["UserId"] = userId.Value.ToString("N") }
            },
            // Two first requests at once get the same customer from Stripe.
            new RequestOptions { IdempotencyKey = $"customer-{userId.Value:N}" },
            cancellationToken);

        await dbContext.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO stripe_accounts ("UserId", "AccountId") VALUES ({userId.Value}, {customer.Id})
             ON CONFLICT ("UserId") DO NOTHING
             """, cancellationToken);
        return customer.Id;
    }
}

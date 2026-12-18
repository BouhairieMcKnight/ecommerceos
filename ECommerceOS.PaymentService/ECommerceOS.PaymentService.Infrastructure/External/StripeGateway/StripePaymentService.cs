namespace ECommerceOS.PaymentService.Infrastructure.External.StripeGateway;

public class StripePaymentService(
    SetupIntentService setupService,
    CustomerService customerService,
    StripeCustomers customers,
    PaymentDbContext dbContext,
    PaymentMethodService paymentMethodService) : IPaymentService
{
    public async Task<Result> DeletePaymentAsync(PaymentId paymentId, CancellationToken cancellationToken = default)
    {
        var metadata = await dbContext.Set<PaymentMetadata>()
            .AsNoTracking()
            .Where(p => p.PaymentId == paymentId)
            .Select(p => p.Id)
            .FirstOrDefaultAsync(cancellationToken);

        if (metadata is null)
        {
            return Result.Failure(PaymentErrors.NotFoundByPaymentId(paymentId));
        }

        await paymentMethodService.DetachAsync(metadata, cancellationToken: cancellationToken);
        return Result.Success();
    }
    
    public async Task<List<string>> GetPaymentMethodsAsync(
        UserId userId, 
        string paymentMethod,
        CancellationToken cancellationToken = default)
    {
        var customerId = await customers.GetOrCreateAsync(userId, cancellationToken);
        
        var customer = await customerService.GetAsync(customerId, cancellationToken: cancellationToken);
        
        var paymentMethodOptions = new PaymentMethodListOptions
        {
            Customer = customer.Id,
            Type = paymentMethod
        };
        
        var paymentMethods = await paymentMethodService
            .ListAsync(paymentMethodOptions, cancellationToken: cancellationToken);
        
        return paymentMethods.Select(p => p.Id).ToList();
    }

    /// <summary>
    /// Records a Stripe payment method as one of the buyer's payment methods, if it is not recorded yet.
    /// Returns the buyer-facing <see cref="PaymentId"/>.
    /// </summary>
    public async Task<PaymentId> SavePaymentMethodAsync(
        UserId userId,
        string paymentMethodId,
        string? stripeCustomerId,
        CancellationToken cancellationToken = default)
    {
        var existing = await dbContext.Set<PaymentMetadata>()
            .AsNoTracking()
            .Where(p => p.Id == paymentMethodId)
            .Select(p => p.PaymentId)
            .FirstOrDefaultAsync(cancellationToken);

        if (existing is not null)
        {
            return existing;
        }

        var paymentMethod = await paymentMethodService.GetAsync(paymentMethodId, cancellationToken: cancellationToken);
        var customerId = stripeCustomerId ?? paymentMethod.CustomerId ?? await dbContext.Set<StripeAccount>()
            .AsNoTracking()
            .Where(a => a.UserId == userId)
            .Select(a => a.AccountId)
            .FirstOrDefaultAsync(cancellationToken) ?? string.Empty;

        var paymentId = new PaymentId(Guid.NewGuid());
        var metadata = StripePaymentMetadata.Create(paymentMethodId, customerId, paymentId, paymentMethod.Type);
        var payment = Payment.Create(userId, metadata, paymentId)
            .Bind(p => p.ChangePaymentStatus(nameof(PaymentStatus.Validated)));

        if (!payment.IsSuccess)
        {
            throw new InvalidOperationException($"Payment method {paymentMethodId} could not be recorded.");
        }

        await dbContext.Set<Payment>().AddAsync(payment.Value!, cancellationToken);
        await dbContext.SaveChangesAsync(cancellationToken);

        return paymentId;
    }

    public async Task<Result<string>> RegisterPaymentMethodAsync(
        UserId userId,
        string paymentMethodType,
        CancellationToken cancellationToken = default)
    {
        var customerId = await customers.GetOrCreateAsync(userId, cancellationToken);
        
        var options = new SetupIntentCreateOptions
        {
            PaymentMethodTypes = new List<string> { paymentMethodType },
            Customer = customerId,
            Usage = "off_session",
            Metadata = new Dictionary<string, string>
            {
                ["UserId"] = userId.Value.ToString("D")
            }
        };

        var requestOptions = new RequestOptions
        {
            IdempotencyKey = Guid.NewGuid().ToString()
        };

        var intent = await setupService.CreateAsync(options, requestOptions, cancellationToken);

        return Result<string>.Success(intent.ClientSecret ?? intent.Id);
    }
}

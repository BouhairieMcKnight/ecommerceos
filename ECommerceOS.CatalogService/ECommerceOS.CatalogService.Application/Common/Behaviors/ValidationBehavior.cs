using FluentValidation.Results;

namespace ECommerceOS.CatalogService.Application.Common.Behaviors;

public class ValidationBehavior<TRequest, TResponse>(IEnumerable<IValidator<TRequest>> validators)
    : IPipelineBehavior<TRequest, TResponse>
    where TRequest : IRequest<TResponse>
    where TResponse : Result
{

    public async Task<TResponse> Handle(
        TRequest request,
        RequestHandlerDelegate<TResponse> next,
        CancellationToken cancellationToken)
    {
        if (!validators.Any())
        {
            return await next(cancellationToken);
        }

        // One at a time: validators share the request's DbContext, which does not allow concurrent queries.
        var failures = new List<ValidationFailure>();
        foreach (var validator in validators)
        {
            var validation = await validator.ValidateAsync(request, cancellationToken);
            failures.AddRange(validation.Errors);
        }

        Error[] errors = failures
            .Where(failure => failure is not null)
            .Select(failure => Error.Validation(
                failure.PropertyName,
                failure.ErrorMessage))
            .Distinct()
            .ToArray();

        if (errors.Any())
        {
            return FailureFactory.Create<TResponse>(errors);
        }

        return await next(cancellationToken);
    }
}
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ECommerceOS.Shared.DTOs.Command;
using ECommerceOS.Shared.Result;
using MediatR;

namespace ECommerceOS.Shared.Idempotency;

/// <summary>
/// Repeating a request with the same key returns the first successful answer without doing the work again.
/// A failed request gives its key back, so it can be retried. While the first is still running, a repeat gets a 409.
/// Register it before validation: a repeat must not be validated against what the first request changed.
/// </summary>
public class IdempotencyBehavior<TRequest, TResponse>(
    IIdempotencyService requests,
    ILogger<IdempotencyBehavior<TRequest, TResponse>> logger)
    : IPipelineBehavior<TRequest, TResponse>
    where TRequest : IIdempotentCommand
    where TResponse : Result.Result
{
    public async Task<TResponse> Handle(
        TRequest request,
        RequestHandlerDelegate<TResponse> next,
        CancellationToken cancellationToken)
    {
        var id = RequestId(request);

        if (!await requests.TryBeginAsync(id, typeof(TRequest).Name, cancellationToken))
        {
            var saved = await requests.GetResponseAsync(id, cancellationToken);
            return saved is not null
                ? SavedResponse<TResponse>.Read(saved)
                : FailureFactory.Create<TResponse>([Error.Conflict(
                    "Request.InProgress", "A request with this idempotency key is still being processed.")]);
        }

        TResponse response;
        try
        {
            response = await next(cancellationToken);
        }
        catch
        {
            await ReleaseAsync(id);
            throw;
        }

        if (!response.IsSuccess)
        {
            await ReleaseAsync(id);
            return response;
        }

        try
        {
            // Not the caller's token: the work is done, so its answer is saved even if the caller has gone.
            await requests.CompleteAsync(id, SavedResponse<TResponse>.Write(response), CancellationToken.None);
        }
        catch (Exception ex)
        {
            // The key stays claimed, so a repeat gets a 409 rather than doing the work twice.
            logger.LogError(ex, "Could not save the answer to {Request} {Id}", typeof(TRequest).Name, id);
        }

        return response;
    }

    private async Task ReleaseAsync(Guid id)
    {
        try
        {
            await requests.ReleaseAsync(id, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not release {Request} {Id}; its key cannot be used again", typeof(TRequest).Name, id);
        }
    }

    /// <summary>The same key from another user, or for another command, is a different request.</summary>
    private static Guid RequestId(TRequest request) => new(SHA256.HashData(Encoding.UTF8.GetBytes(
        $"{typeof(TRequest).Name}|{request.IdempotencyOwner?.Value}|{request.IdempotentCommandId}")).AsSpan(0, 16));
}

/// <summary>Turns a successful <see cref="Result.Result"/> or <see cref="Result{T}"/> into text and back.</summary>
internal static class SavedResponse<TResponse> where TResponse : Result.Result
{
    private static readonly Type? ValueType =
        typeof(TResponse).IsGenericType ? typeof(TResponse).GetGenericArguments()[0] : null;

    public static string Write(TResponse response) => ValueType is null
        ? string.Empty
        : JsonSerializer.Serialize(typeof(TResponse).GetProperty(nameof(Result<object>.Value))!.GetValue(response), ValueType);

    public static TResponse Read(string saved) => ValueType is null
        ? (TResponse)Result.Result.Success()
        : (TResponse)typeof(TResponse).GetMethod(nameof(Result<object>.Success), [ValueType])!
            .Invoke(null, [JsonSerializer.Deserialize(saved, ValueType)])!;
}

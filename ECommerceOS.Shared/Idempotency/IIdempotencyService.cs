namespace ECommerceOS.Shared.Idempotency;

/// <summary>
/// Remembers requests and their answers. Implementations must write directly to the database, not through tracked
/// entities: saving those would also save whatever a failed handler left behind.
/// </summary>
public interface IIdempotencyService
{
    /// <summary>Claims the request. False when it was claimed before; only one of several simultaneous calls gets true.</summary>
    Task<bool> TryBeginAsync(Guid requestId, string requestName, CancellationToken cancellationToken = default);

    /// <summary>The saved answer, or null when the request has none (yet).</summary>
    Task<string?> GetResponseAsync(Guid requestId, CancellationToken cancellationToken = default);

    Task CompleteAsync(Guid requestId, string response, CancellationToken cancellationToken = default);

    /// <summary>Forgets a request that failed, so that it can be sent again.</summary>
    Task ReleaseAsync(Guid requestId, CancellationToken cancellationToken = default);

    /// <summary>Forgets every request made before the given time, answered or not, and returns how many there were.</summary>
    Task<int> DeleteOlderThanAsync(DateTimeOffset time, CancellationToken cancellationToken = default);
}

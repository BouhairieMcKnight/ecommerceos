using System.Reflection;

namespace ECommerceOS.Shared.Result;

public static class FailureFactory
{
    /// <summary>
    /// Builds a failure of the exact result type a pipeline behavior must return. A plain <see cref="Result"/>
    /// cannot be cast to <see cref="Result{T}"/>, so the closed type's own Failure method is used.
    /// </summary>
    public static TResult Create<TResult>(Error[] errors) where TResult : Result => Cache<TResult>.Failure(errors);

    private static class Cache<TResult> where TResult : Result
    {
        public static readonly Func<Error[], TResult> Failure = typeof(TResult)
            .GetMethod(nameof(Result.Failure), BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly,
                [typeof(Error[])])!
            .CreateDelegate<Func<Error[], TResult>>();
    }
}

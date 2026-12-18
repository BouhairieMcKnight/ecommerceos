namespace ECommerceOS.Shared.RateLimiting;

/// <summary>
/// Names of the endpoint rate-limit policies registered by ServiceDefaults (AddServiceRateLimiting).
/// Every request is also subject to the global per-user / per-IP limit.
/// </summary>
public static class RateLimitPolicies
{
    /// <summary>Endpoints that move money or create Stripe objects: limited per user.</summary>
    public const string Payments = "payments";

    /// <summary>Product creation and image uploads: limited per user.</summary>
    public const string Uploads = "uploads";
}

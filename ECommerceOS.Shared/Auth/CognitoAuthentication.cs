using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Options;

namespace ECommerceOS.Shared.Auth;

/// <summary>Configuration section <c>Cognito</c>.</summary>
public sealed class CognitoOptions
{
    public const string SectionName = "Cognito";

    /// <summary>The user pool's issuer URL, e.g. https://cognito-idp.us-east-1.amazonaws.com/us-east-1_AbCdEf.</summary>
    [Required]
    public string Authority { get; set; } = string.Empty;

    /// <summary>The app client whose tokens are accepted.</summary>
    [Required]
    public string ClientId { get; set; } = string.Empty;
}

/// <summary>Cognito groups, used as roles. A user in neither group is a customer.</summary>
public static class Roles
{
    /// <summary>Joined through seller onboarding in the payment service.</summary>
    public const string Seller = "Seller";

    /// <summary>Assigned by staff in AWS only; no endpoint grants it.</summary>
    public const string Admin = "Admin";
}

public static class CognitoAuthentication
{
    private const string GroupsClaim = "cognito:groups";

    /// <summary>Accepts access tokens issued by the Cognito user pool, checked against its published signing keys.</summary>
    public static void AddCognitoAuthentication(this IHostApplicationBuilder builder)
    {
        builder.Services.AddOptions<CognitoOptions>()
            .BindConfiguration(CognitoOptions.SectionName)
            .ValidateDataAnnotations()
            .ValidateOnStart();

        builder.Services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
            .Configure<IOptions<CognitoOptions>>((options, cognito) => Configure(options, cognito.Value));

        builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer();
        builder.Services.AddAuthorization();
    }

    private static void Configure(JwtBearerOptions options, CognitoOptions cognito)
    {
        options.Authority = cognito.Authority;
        // Only the local emulator has an http address.
        options.RequireHttpsMetadata = cognito.Authority.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        options.TokenValidationParameters.RoleClaimType = GroupsClaim;
        options.TokenValidationParameters.ClockSkew = TimeSpan.FromSeconds(30);
        // Cognito access tokens have no "aud"; the client is in "client_id", checked below.
        options.TokenValidationParameters.ValidateAudience = false;
        options.Events = new JwtBearerEvents
        {
            OnTokenValidated = context =>
            {
                // ID tokens are signed with the same keys, but are meant for the app and not for the API.
                if (context.Principal?.FindFirst("token_use")?.Value != "access"
                    || context.Principal.FindFirst("client_id")?.Value != cognito.ClientId)
                {
                    context.Fail("Not an access token of this app client.");
                }

                return Task.CompletedTask;
            }
        };
    }
}

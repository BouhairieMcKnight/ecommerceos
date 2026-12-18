using System.ComponentModel.DataAnnotations;
using Amazon;
using Amazon.CognitoIdentityProvider;
using Amazon.Runtime;
using ECommerceOS.Shared.Auth;
using Microsoft.AspNetCore.Builder;

namespace ECommerceOS.PaymentService.Infrastructure.External.Cognito;

/// <summary>Also bound from the "Cognito" section: what calling Cognito needs on top of checking its tokens.</summary>
public sealed class CognitoDirectoryOptions
{
    /// <summary>Starts with the pool's region, e.g. us-east-1_AbCdEf.</summary>
    [Required]
    public string UserPoolId { get; set; } = string.Empty;

    /// <summary>Address of the local emulator. Empty on AWS.</summary>
    public string ServiceUrl { get; set; } = string.Empty;
}

public static class CognitoServiceCollectionExtensions
{
    public static void AddCognitoUserDirectory(this WebApplicationBuilder builder)
    {
        builder.Services.AddOptions<CognitoDirectoryOptions>()
            .BindConfiguration(CognitoOptions.SectionName)
            .ValidateDataAnnotations()
            .ValidateOnStart();

        builder.Services.AddSingleton<IAmazonCognitoIdentityProvider>(sp =>
        {
            var settings = sp.GetRequiredService<IOptions<CognitoDirectoryOptions>>().Value;

            return string.IsNullOrWhiteSpace(settings.ServiceUrl)
                // On AWS the credentials are the task role's.
                ? new AmazonCognitoIdentityProviderClient(
                    RegionEndpoint.GetBySystemName(settings.UserPoolId.Split('_')[0]))
                // The emulator wants a signed request but does not check the signature.
                : new AmazonCognitoIdentityProviderClient(
                    new BasicAWSCredentials("local", "local"),
                    new AmazonCognitoIdentityProviderConfig { ServiceURL = settings.ServiceUrl });
        });
        builder.Services.AddScoped<IUserDirectory, CognitoUserDirectory>();
    }
}

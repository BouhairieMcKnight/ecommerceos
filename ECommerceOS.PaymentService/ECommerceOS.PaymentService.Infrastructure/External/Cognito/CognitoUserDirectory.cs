using Amazon.CognitoIdentityProvider;
using Amazon.CognitoIdentityProvider.Model;
using ECommerceOS.Shared.Auth;

namespace ECommerceOS.PaymentService.Infrastructure.External.Cognito;

/// <summary>The pool signs users in by email, so Cognito's username is the same id as the token's "sub".</summary>
public sealed class CognitoUserDirectory(
    IAmazonCognitoIdentityProvider cognito,
    IOptions<CognitoDirectoryOptions> options) : IUserDirectory
{
    public async Task<UserContact> GetContactAsync(UserId userId, CancellationToken cancellationToken = default)
    {
        var user = await cognito.AdminGetUserAsync(new AdminGetUserRequest
        {
            UserPoolId = options.Value.UserPoolId,
            Username = userId.Value.ToString("D")
        }, cancellationToken);

        string? Attribute(string name) => user.UserAttributes.FirstOrDefault(a => a.Name == name)?.Value;

        return new UserContact(
            Attribute("email") ?? throw new InvalidOperationException($"User {userId.Value} has no email address."),
            Attribute("name"));
    }

    public Task AddToSellersAsync(UserId userId, CancellationToken cancellationToken = default) =>
        cognito.AdminAddUserToGroupAsync(new AdminAddUserToGroupRequest
        {
            UserPoolId = options.Value.UserPoolId,
            Username = userId.Value.ToString("D"),
            GroupName = Roles.Seller
        }, cancellationToken);
}

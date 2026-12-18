using Aspire.Hosting.ApplicationModel;

/// <summary>
/// Local stand-in for Amazon Cognito. Apps sign users up and in by calling it directly, as they do on AWS.
/// It sends no email: confirmation codes appear in the container's log. Users are lost when it stops.
/// </summary>
internal static class CognitoEmulator
{
    // Tokens carry the issuer address, so the port is fixed.
    private const string Address = "http://localhost:9229";
    private const string UserPoolId = "local_ecommerceos";
    private const string ClientId = "ecommerceos-local";

    public static IResourceBuilder<ContainerResource> AddCognitoEmulator(this IDistributedApplicationBuilder builder) =>
        builder.AddContainer("cognito", "jagregory/cognito-local")
            // The image has no useful version tags.
            .WithImageSHA256("a5ad30d01da5016a38535a717f6e1642d1b37f886a7b17e90b67f6e5ad134831")
            .WithHttpEndpoint(port: 9229, targetPort: 9229)
            .WithHttpHealthCheck("/health")
            .WithContainerFiles("/app/.cognito",
            [
                new ContainerFile { Name = "config.json", Contents = Config },
                new ContainerDirectory
                {
                    Name = "db",
                    Entries =
                    [
                        new ContainerFile { Name = "clients.json", Contents = Clients },
                        new ContainerFile { Name = $"{UserPoolId}.json", Contents = UserPool }
                    ]
                }
            ]);

    public static IResourceBuilder<ProjectResource> WithCognito(
        this IResourceBuilder<ProjectResource> project, IResourceBuilder<ContainerResource> cognito) =>
        project
            .WithEnvironment("Cognito__Authority", $"{Address}/{UserPoolId}")
            .WithEnvironment("Cognito__ClientId", ClientId)
            .WithEnvironment("Cognito__UserPoolId", UserPoolId)
            .WithEnvironment("Cognito__ServiceUrl", Address)
            .WaitFor(cognito);

    private const string Config = $$"""{ "TokenConfig": { "IssuerDomain": "{{Address}}" } }""";

    private const string Clients =
        $$"""
        {
          "Clients": {
            "{{ClientId}}": {
              "ClientId": "{{ClientId}}",
              "ClientName": "web",
              "UserPoolId": "{{UserPoolId}}",
              "ExplicitAuthFlows": ["ALLOW_USER_PASSWORD_AUTH", "ALLOW_REFRESH_TOKEN_AUTH"],
              "AccessTokenValidity": 60,
              "IdTokenValidity": 60,
              "RefreshTokenValidity": 30,
              "TokenValidityUnits": { "AccessToken": "minutes", "IdToken": "minutes", "RefreshToken": "days" }
            }
          }
        }
        """;

    private const string UserPool =
        $$"""
        {
          "Users": {},
          "Groups": { "Seller": { "GroupName": "Seller" }, "Admin": { "GroupName": "Admin" } },
          "Options": {
            "Id": "{{UserPoolId}}",
            "Name": "ecommerceos",
            "UsernameAttributes": ["email"],
            "AutoVerifiedAttributes": ["email"],
            "MfaConfiguration": "OFF"
          }
        }
        """;
}

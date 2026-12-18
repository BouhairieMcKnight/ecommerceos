using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using ECommerceOS.CatalogService.Application.Products.Command.CreateProduct;
using ECommerceOS.CatalogService.Application.Products.Command.UploadProductImages;
using ECommerceOS.CatalogService.Presentation.Product.Post;
using ECommerceOS.CatalogService.Presentation.Product.UploadImages;
using ECommerceOS.Shared.Auth;
using ECommerceOS.Shared.Result;
using MediatR;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace ECommerceOS.Checkout.Tests;

/// <summary>A protected API and the user pool it trusts, over real HTTP: the API downloads the pool's signing keys.</summary>
public sealed class CognitoAuthenticationTests : IAsyncLifetime
{
    private const string ClientId = "web-client";
    private static readonly string User = Guid.NewGuid().ToString("D");
    private static readonly Guid Product = Guid.NewGuid();

    private readonly RsaSecurityKey _poolKey = new(RSA.Create(2048)) { KeyId = "pool-key" };
    private readonly HttpClient _http = new();
    private readonly RecordingSender _sender = new();
    private WebApplication _pool = null!;
    private WebApplication _api = null!;

    private string Issuer => $"{_pool.Urls.First()}/pool";

    public async Task InitializeAsync()
    {
        _pool = NewApp().Build();
        _pool.MapGet("/pool/.well-known/openid-configuration", () => Results.Json(new Dictionary<string, string>
        {
            ["issuer"] = Issuer,
            ["jwks_uri"] = $"{Issuer}/.well-known/jwks.json"
        }));
        _pool.MapGet("/pool/.well-known/jwks.json", () =>
        {
            var key = _poolKey.Rsa.ExportParameters(false);
            return Results.Json(new
            {
                keys = new[]
                {
                    new
                    {
                        kty = "RSA", use = "sig", alg = "RS256", kid = _poolKey.KeyId,
                        n = Base64UrlEncoder.Encode(key.Modulus), e = Base64UrlEncoder.Encode(key.Exponent)
                    }
                }
            });
        });
        await _pool.StartAsync();

        var builder = NewApp();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Cognito:Authority"] = Issuer,
            ["Cognito:ClientId"] = ClientId
        });
        builder.AddCognitoAuthentication();
        builder.Services.AddSingleton<ISender>(_sender);
        _api = builder.Build();
        _api.UseAuthentication();
        _api.UseAuthorization();
        _api.MapGet("/me", (HttpContext context) => context.User.FindFirstValue(ClaimTypes.NameIdentifier))
            .RequireAuthorization();
        _api.MapGet("/seller", () => "ok").RequireAuthorization(policy => policy.RequireRole(Roles.Seller, Roles.Admin));
        var products = _api.MapGroup("/products");
        products.MapProductPostEndpoint();
        products.MapPutImagesEndpoint();
        await _api.StartAsync();
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await _api.DisposeAsync();
        await _pool.DisposeAsync();
    }

    [Fact]
    public async Task AccessToken_IdentifiesTheUser()
    {
        var response = await Get("/me", Token());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(User, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Groups_AreRoles()
    {
        Assert.Equal(HttpStatusCode.Forbidden, (await Get("/seller", Token())).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Get("/seller", Token(groups: ["Seller"]))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Get("/seller", Token(groups: ["Other", "Admin"]))).StatusCode);
    }

    [Fact]
    public async Task OnlySellersAndAdmins_CreateProducts()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await CreateProduct(null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await CreateProduct(Token())).StatusCode);
        Assert.Empty(_sender.Requests);

        await CreateProduct(Token(groups: ["Seller"]));
        await CreateProduct(Token(groups: ["Admin"]));

        Assert.Equal(2, _sender.Requests.Count);
        Assert.All(_sender.Requests, request =>
            Assert.Equal(User, Assert.IsType<CreateProductCommand>(request).SellerId!.Value.ToString("D")));
    }

    [Fact]
    public async Task ImageUploads_CarryWhoIsUploading()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await UploadImage(null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await UploadImage(Token())).StatusCode);
        Assert.Empty(_sender.Requests);

        // The test's sender answers every command with "not found".
        Assert.Equal(HttpStatusCode.NotFound, (await UploadImage(Token(groups: ["Seller"]))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await UploadImage(Token(groups: ["Admin"]))).StatusCode);

        var uploads = _sender.Requests.Cast<UploadProductImagesCommand>().ToList();
        Assert.Equal([false, true], uploads.Select(u => u.IsAdmin));
        Assert.All(uploads, upload =>
        {
            Assert.Equal(User, upload.UserId!.Value.ToString("D"));
            Assert.Equal(Product, upload.ProductId.Value);
            Assert.Equal("front.jpg", Assert.Single(upload.ImageNames));
            Assert.Single(upload.Files);
        });
    }

    [Fact]
    public async Task OtherTokens_AreRejected()
    {
        var foreignKey = new RsaSecurityKey(RSA.Create(2048)) { KeyId = _poolKey.KeyId };

        foreach (var token in new[]
                 {
                     null,
                     Token(use: "id"),
                     Token(clientId: "another-app"),
                     Token(issuer: "https://elsewhere.example"),
                     Token(expires: DateTime.UtcNow.AddMinutes(-5)),
                     Token(key: foreignKey)
                 })
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await Get("/me", token)).StatusCode);
        }
    }

    private static WebApplicationBuilder NewApp()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Configuration["urls"] = "http://127.0.0.1:0";
        return builder;
    }

    private Task<HttpResponseMessage> Get(string path, string? token) => Send(HttpMethod.Get, path, token);

    private Task<HttpResponseMessage> CreateProduct(string? token) =>
        Send(HttpMethod.Post, "/products/create-product", token, JsonContent.Create(new
        {
            name = "Lamp",
            description = "A lamp",
            price = new { currencyValue = new { code = "USD", symbol = "$", decimalPlaces = 2 }, amount = 1500 },
            quantity = 1,
            filenames = Array.Empty<string>()
        }));

    private Task<HttpResponseMessage> UploadImage(string? token) =>
        Send(HttpMethod.Put, "/products/upload-images", token, new MultipartFormDataContent
        {
            { new StringContent(Product.ToString("D")), "productId" },
            { new StringContent("front.jpg"), "imageNames" },
            { new ByteArrayContent([1, 2, 3]), "files", "front.jpg" }
        });

    private async Task<HttpResponseMessage> Send(HttpMethod method, string path, string? token, HttpContent? content = null)
    {
        using var request = new HttpRequestMessage(method, _api.Urls.First() + path) { Content = content };
        request.Headers.Add("X-Idempotency-Key", Guid.NewGuid().ToString());
        request.Headers.Authorization = token is null ? null : new AuthenticationHeaderValue("Bearer", token);
        return await _http.SendAsync(request);
    }

    private string Token(
        string use = "access",
        string clientId = ClientId,
        string? issuer = null,
        string[]? groups = null,
        DateTime? expires = null,
        SecurityKey? key = null)
    {
        var claims = new Dictionary<string, object> { ["sub"] = User, ["token_use"] = use, ["client_id"] = clientId };
        if (groups is not null)
        {
            claims["cognito:groups"] = groups;
        }

        var expiry = expires ?? DateTime.UtcNow.AddMinutes(5);
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer ?? Issuer,
            Claims = claims,
            NotBefore = expiry.AddHours(-1),
            IssuedAt = expiry.AddHours(-1),
            Expires = expiry,
            SigningCredentials = new SigningCredentials(key ?? _poolKey, SecurityAlgorithms.RsaSha256)
        });
    }

    /// <summary>Records what the endpoint sent on, and answers with a failure so nothing has to be created.</summary>
    private sealed class RecordingSender : ISender
    {
        public List<object> Requests { get; } = [];

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult((TResponse)(object)Result<CreateProductCommandResponse>.Failure(Error.NotFound("test", "not created")));
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default)
            where TRequest : IRequest => throw new NotSupportedException();

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(
            IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}

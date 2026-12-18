using System.Reflection;
using ECommerceOS.CatalogService.Application.Common.Interfaces;
using ECommerceOS.CatalogService.Application.Products.Command.UploadProductImages;
using ECommerceOS.Shared.ValueObjects;

namespace ECommerceOS.CatalogService.Domain.Tests.Products;

public class UploadProductImagesTests
{
    private static readonly ProductId Product = new(Guid.NewGuid());
    private static readonly UserId Seller = new(Guid.NewGuid());
    private static readonly UserId Other = new(Guid.NewGuid());

    [Fact]
    public async Task OnlyTheProductsSellerOrAnAdmin_MayUpload()
    {
        Assert.True(await IsAllowed(Seller, isAdmin: false));
        Assert.True(await IsAllowed(Other, isAdmin: true));
        Assert.False(await IsAllowed(Other, isAdmin: false));
        Assert.False(await IsAllowed(null, isAdmin: false));
    }

    private static async Task<bool> IsAllowed(UserId? user, bool isAdmin)
    {
        var validator = new UploadProductImagesCommandValidator(DispatchProxy.Create<ICatalogRepository, OneProduct>());
        var command = new UploadProductImagesCommand(Guid.NewGuid(), [], Product, [], user, isAdmin);
        return (await validator.ValidateAsync(command)).IsValid;
    }

    /// <summary>A catalog with one product; must be public for DispatchProxy.</summary>
    public class OneProduct : DispatchProxy
    {
        protected override object Invoke(MethodInfo? method, object?[]? args) =>
            method!.Name == nameof(ICatalogRepository.VerifySellerProductAsync)
                ? Task.FromResult(Product.Equals(args![0]) && Seller.Equals(args[1]))
                : throw new NotSupportedException(method.Name);
    }
}

namespace ECommerceOS.CatalogService.Domain.Products;

/// <summary>A link to one image of a product. <see cref="Id"/> is set by the database and keeps the order they were added in.</summary>
public sealed class ProductImage
{
    public long Id { get; private set; }
    public string Url { get; private set; }

    internal ProductImage(string url)
    {
        Url = url;
    }
}

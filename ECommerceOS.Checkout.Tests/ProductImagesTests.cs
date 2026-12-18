using ECommerceOS.CatalogService.Application.Common.Interfaces;
using ECommerceOS.CatalogService.Application.Products.Command.UploadProductImages;
using ECommerceOS.CatalogService.Application.Products.Query.GetProduct;
using ECommerceOS.CatalogService.Application.Products.Query.GetProducts;
using ECommerceOS.CatalogService.Domain.Products;
using ECommerceOS.CatalogService.Infrastructure.Persistence.Data;
using ECommerceOS.CatalogService.Infrastructure.Persistence.Data.Configurations;
using ECommerceOS.Shared.ValueObjects;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace ECommerceOS.Checkout.Tests;

/// <summary>Image links are stored with the product and shown on the product page and in the product list.</summary>
public sealed class ProductImagesTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    [Fact]
    public async Task UploadedImages_ShowOnThePageAndInTheList()
    {
        await using var world = new CheckoutWorld();
        await world.StartAsync(postgres.ConnectionString);
        var lamp = await world.AddProductAsync(cents: 1500, stock: 10);

        // Read first, so that stale cached answers would be noticed.
        Assert.Empty(await PageAsync(world, lamp.Id));
        Assert.Equal("", await ListAsync(world, lamp.Id));

        await UploadAsync(world, lamp, "front.jpg", "back.jpg", "side.jpg");
        Assert.Equal(Urls(lamp, "front.jpg", "back.jpg", "side.jpg"), await PageAsync(world, lamp.Id));
        Assert.Equal(Urls(lamp, "front.jpg").Single(), await ListAsync(world, lamp.Id));

        // A known name replaces the file; only the new name adds a link.
        await UploadAsync(world, lamp, "back.jpg", "top.jpg");
        Assert.Equal(Urls(lamp, "front.jpg", "back.jpg", "side.jpg", "top.jpg"), await PageAsync(world, lamp.Id));
    }

    [Fact]
    public async Task ImagesNamedAtCreation_AreSaved()
    {
        await using var world = new CheckoutWorld();
        await world.StartAsync(postgres.ConnectionString);
        var lamp = NewLamp();
        Assert.True(lamp.UploadImage("https://cdn/b.jpg").IsSuccess);
        Assert.True(lamp.UploadImage("https://cdn/a.jpg").IsSuccess);

        await CheckoutWorld.InScope<ICatalogRepository>(world.Catalog, repository => repository.AddAsync(lamp));

        Assert.Equal(["https://cdn/b.jpg", "https://cdn/a.jpg"], await PageAsync(world, lamp.Id));
    }

    [Fact]
    public async Task UploadsAtTheSameTime_KeepEveryLink()
    {
        await using var world = new CheckoutWorld();
        await world.StartAsync(postgres.ConnectionString);
        var lamp = await world.AddProductAsync(cents: 1500, stock: 10);

        await using var first = world.Catalog.CreateAsyncScope();
        await using var second = world.Catalog.CreateAsyncScope();
        var (one, two) = (first.ServiceProvider.GetRequiredService<ICatalogRepository>(),
            second.ServiceProvider.GetRequiredService<ICatalogRepository>());
        var (a, b) = ((await one.GetByIdAsync(lamp.Id)).Value!, (await two.GetByIdAsync(lamp.Id)).Value!);
        a.UploadImage("https://cdn/a.jpg");
        b.UploadImage("https://cdn/b.jpg");
        await one.UpdateAsync(a);
        await two.UpdateAsync(b);

        Assert.Equal(["https://cdn/a.jpg", "https://cdn/b.jpg"], await PageAsync(world, lamp.Id));
    }

    [Fact]
    public async Task ExistingDatabase_GetsTheSameTable()
    {
        await using var world = new CheckoutWorld();
        await world.StartAsync(postgres.ConnectionString);
        var lamp = await world.AddProductAsync(cents: 1500, stock: 10);

        await CheckoutWorld.InScope<CatalogDbContext>(world.Catalog, async db =>
        {
            var fromModel = await DescribeAsync(db);
            Assert.Contains("FOREIGN KEY", fromModel);
            Assert.Contains("UNIQUE INDEX", fromModel);
            await db.Database.ExecuteSqlRawAsync(ProductConfiguration.EnsureImagesTableSql); // Leaves an existing table alone.
            Assert.Equal(fromModel, await DescribeAsync(db));
            await db.Database.ExecuteSqlRawAsync("DROP TABLE product_images");
            await db.Database.ExecuteSqlRawAsync(ProductConfiguration.EnsureImagesTableSql);
            Assert.Equal(fromModel, await DescribeAsync(db));
        });

        await UploadAsync(world, lamp, "front.jpg");
        Assert.Equal(Urls(lamp, "front.jpg"), await PageAsync(world, lamp.Id));

        await CheckoutWorld.InScope<ICatalogRepository>(world.Catalog, async repository =>
            await repository.DeleteAsync((await repository.GetByIdAsync(lamp.Id)).Value!));
        await CheckoutWorld.InScope<CatalogDbContext>(world.Catalog, async db =>
            Assert.Equal(0, await db.Database.SqlQueryRaw<int>("SELECT count(*)::int AS \"Value\" FROM product_images").SingleAsync()));
    }

    private static Product NewLamp() => Product.Create(new UserId(Guid.NewGuid()), Money.Create("usd", 1500m)!,
        Sku.Create("SKU000000000001")!, "Lamp", "A lamp", 10).Value!;

    private static string[] Urls(Product product, params string[] names) =>
        names.Select(name => $"https://cdn/{product.Id}/{name}").ToArray();

    private static Task UploadAsync(CheckoutWorld world, Product product, params string[] names) =>
        CheckoutWorld.SendAsync(world.Catalog, new UploadProductImagesCommand(
            Guid.NewGuid(),
            names.Select(name => (IFormFile)new FormFile(new MemoryStream([1, 2, 3]), 0, 3, "files", name)).ToList(),
            product.Id, [.. names], product.SellerId, IsAdmin: false));

    private static async Task<IReadOnlyCollection<string>> PageAsync(CheckoutWorld world, ProductId id)
    {
        await using var scope = world.Catalog.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<ISender>().Send(new GetProductQuery(id))).Value!.ImageUrls;
    }

    private static async Task<string> ListAsync(CheckoutWorld world, ProductId id)
    {
        await using var scope = world.Catalog.CreateAsyncScope();
        var page = await scope.ServiceProvider.GetRequiredService<ISender>().Send(new GetProductsQuery(null, null, null, null, 1, 10));
        return page.Value!.Items.Single(item => item.ProductId == id).ImageUrl;
    }

    private static async Task<string> DescribeAsync(DbContext db)
    {
        await using var connection = new NpgsqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT string_agg(line, E'\n' ORDER BY line) FROM (
                SELECT concat_ws(' ', column_name, data_type, is_nullable, identity_generation) AS line
                FROM information_schema.columns WHERE table_name = 'product_images'
                UNION ALL SELECT indexdef FROM pg_indexes WHERE tablename = 'product_images'
                UNION ALL SELECT conname || ' ' || pg_get_constraintdef(oid) FROM pg_constraint
                WHERE conrelid = 'product_images'::regclass AND contype <> 'n') lines
            """, connection);
        return (string)(await command.ExecuteScalarAsync())!;
    }
}

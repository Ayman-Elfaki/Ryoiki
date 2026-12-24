using System.Globalization;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Ryoiki;
using Ryoiki.EntityFrameworkCore;
using Shop.Auditing;
using Shop.Catalog.Domain;

namespace Shop.Catalog;

/// <summary>The attribute on the module applies to all of its features. The two hooks add what no attribute describes.</summary>
[Module("catalog"), Audited]
public static partial class CatalogModule
{
    static partial void OnConfigureServices(IServiceCollection services) =>
        services.AddOptions<ReorderOptions>().BindConfiguration("Catalog:Reorder");

    static partial void OnMapEndpoints(IEndpointRouteBuilder endpoints) => endpoints
        .MapGet("/products.csv", async (CatalogDb.Reads reads, ProductCsv csv, CancellationToken cancellationToken) =>
            Results.Text(csv.Write(await reads.Products.OrderBy(row => row.Sku).ToListAsync(cancellationToken)), "text/csv"))
        .WithTags("catalog");
}

public sealed partial class CatalogDb(DbContextOptions<CatalogDb> options) : ModuleDbContext(options)
{
    /// <summary>
    /// "No other product has this SKU" is not something one product can know. The database can, and Ryoiki turns its
    /// refusal into this conflict.
    /// </summary>
    protected override void OnRowsConfigured(ModelBuilder builder) =>
        builder.Entity<ProductRow>().HasIndex(row => row.Sku).IsUnique()
            .HasConflict("product.sku_taken", "Another product has this SKU.");
}

/// <summary>When and how much the shop orders from its suppliers.</summary>
public sealed class ReorderOptions
{
    public int Below { get; set; } = 5;

    public int Units { get; set; } = 25;
}

/// <summary>It has no state, so one instance is enough.</summary>
[Service(ServiceLifetime.Singleton)]
internal sealed class ProductCsv
{
    public string Write(IEnumerable<ProductRow> products) => products.Aggregate(
        new StringBuilder("sku,name,state,price,stock\n"),
        (text, row) => text.Append(CultureInfo.InvariantCulture, $"{row.Sku},\"{row.Name.Value.Replace("\"", "\"\"")}\",{row.State},{row.Price},{row.Stock}\n"),
        text => text.ToString());
}

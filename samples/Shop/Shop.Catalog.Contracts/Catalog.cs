using Ryoiki;
using Shop.Orders.Contracts;

namespace Shop.Catalog.Contracts;

[Id]
public readonly partial record struct ProductId;

[Value<string>(MaxLength = 80)]
public sealed partial record ProductName;

public enum Category
{
    Coffee,
    Tea,
    Equipment,
}

[Event("catalog.price-changed")]
public sealed partial record PriceChanged(ProductId ProductId, Sku Sku, Money Price);

/// <summary>What is for sale right now.</summary>
public sealed record CatalogItem(Sku Sku, ProductName Name, Money Price, int Stock);

/// <summary>What other modules may ask the catalog directly.</summary>
public interface ICatalogLookup
{
    /// <summary>Null if there is no such product, or if it is sold out or discontinued.</summary>
    Task<CatalogItem?> Find(Sku sku, CancellationToken cancellationToken);
}

using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Ryoiki;
using Ryoiki.EntityFrameworkCore;
using Shop.Catalog.Contracts;
using Shop.Catalog.Domain;
using Shop.Orders.Contracts;

namespace Shop.Catalog.Features;

/// <summary>Decides from the caller alone.</summary>
public sealed class Staff : IPolicy
{
    public ValueTask<bool> Allows(ICurrentUser user, CancellationToken cancellationToken) => new(user.HasClaim("role", "staff"));
}

/// <summary>
/// What only staff may do, each with this policy and in an OpenAPI document of its own. A prefix such as <c>/staff</c> could come before their routes.
/// </summary>
[FeatureGroup, Require<Staff>, EndpointGroupName("staff")]
public static class ForStaff;

/// <summary>Decides from the caller and the message, before anything is loaded.</summary>
public sealed class ManagerForLargeAmounts : IPolicy<Restock.Command>
{
    public const int Large = 100;

    public ValueTask<bool> Allows(ICurrentUser user, Restock.Command message, CancellationToken cancellationToken) =>
        new(message.Units.Value <= Large || user.HasClaim("role", "manager"));
}

/// <summary>
/// Anyone may look around. The filters are the same rules that jobs load by, combined. Attributes of ASP.NET Core work here as well.
/// Everyone gets the same, so it is kept in memory until a product changes.
/// </summary>
[Feature(Verb.Get, "/products"), Public, Cached("00:10:00", typeof(Product))]
public static partial class BrowseProducts
{
    public sealed partial record Query(IReadOnlyList<Category>? Category, Money? MaxPrice, bool? HideLow, string? Search, Cursor? Cursor, int Size = 20);

    public sealed record Item(
        ProductId Id, Sku Sku, ProductName Name, Category Category, Money Price, int Stock, bool IsLow, long Version, DateTimeOffset ChangedAt);

    [EndpointSummary("Products on sale")]
    static Task<Result<Page<Item>>> Handle(
        Query query, CatalogDb.Reads reads, IOptions<ReorderOptions> options, CancellationToken cancellationToken)
    {
        var low = new LowOnStock(options.Value.Below);
        List<ISpecification<Product.Listed>> rules = [];
        if (query.Category is { Count: > 0 } categories)
        {
            rules.Add(categories.Select(category => (ISpecification<Product.Listed>)new InCategory(category))
                .Aggregate((left, right) => left | right));
        }

        if (query.MaxPrice is { } price)
        {
            rules.Add(new CostsAtMost(price));
        }

        if (query.HideLow == true)
        {
            rules.Add(!(ISpecification<Product.Listed>)low);
        }

        // Without a rule everything on sale is shown, also what is sold out just now.
        var products = rules.Count > 0
            ? reads.Products.Where(rules.Aggregate((left, right) => left & right))
            : reads.Products.Where(row => row.State != nameof(Product.Discontinued));

        if (query.Search?.Trim().ToLowerInvariant() is { Length: > 0 } search)
        {
            products = products.Where(row => row.Name.Value.ToLower().Contains(search) || row.Sku.Value.ToLower().Contains(search));
        }

        // What has no position yet comes last.
        return products.OrderBy(row => row.Position).ThenBy(row => row.Sku).ToPage(
            query.Cursor,
            query.Size,
            row => new Item(row.Id, row.Sku, row.Name, row.Category!.Value, row.Price!, row.Stock ?? 0, (row.Stock ?? 0) < low.Below, row.Version, row.UpdatedAt),
            withTotal: true,
            cancellationToken: cancellationToken);
    }
}

/// <summary>A whole response that is a file. A browser saves it, because it has a name.</summary>
[Feature(Verb.Get, "/products.csv"), Public, Produces("text/csv")]
public static partial class ExportProducts
{
    static async Task<FileAnswer> Handle(CatalogDb.Reads reads, ProductCsv csv, CancellationToken cancellationToken) => FileAnswer.From(
        Encoding.UTF8.GetBytes(csv.Write(await reads.Products.OrderBy(row => row.Sku).ToListAsync(cancellationToken))), "text/csv; charset=utf-8", "products.csv");
}

[Feature(Verb.Post, "/products", Group = typeof(ForStaff))]
public static partial class ListProduct
{
    public sealed partial record Command(Sku Sku, ProductName Name, Category Category, Money Price, Quantity Stock);

    public sealed record Response(ProductId Id);

    static Decision<Product.Listed> Handle(Command command) => Product.List(
        ProductId.New(), command.Sku, command.Name, command.Category, command.Price, command.Stock);

    static Response Respond(Product.Listed product) => new(product.Id);
}

/// <summary>
/// Without a route it can only be called from code, through its generated <c>Handler</c>. The host fills an empty
/// catalog with it, where nobody is signed in.
/// </summary>
[Feature]
public static partial class ImportProduct
{
    public sealed partial record Command(Sku Sku, ProductName Name, Category Category, Money Price, Quantity Stock);

    static Decision<Product.Listed> Handle(Command command) => Product.List(
        ProductId.New(), command.Sku, command.Name, command.Category, command.Price, command.Stock);
}

/// <summary>
/// Whoever sends the version that they looked at does not overwrite what someone else changed since. Orders reserve units all the time,
/// and that has nothing to do with the price, so without a version it starts over if one comes in between.
/// </summary>
[Feature(Verb.Put, "/products/{id}/price", RetryOnConflict = 3, Group = typeof(ForStaff))]
public static partial class ChangePrice
{
    public sealed partial record Command(ProductId Id, Money Price, long? Version);

    static Decision<Product.Listed> Handle(Command command, [Load(Version = nameof(Command.Version))] Product.Listed product) =>
        product.ChangePrice(command.Price);
}

[Feature(Verb.Patch, "/products/{id}", Group = typeof(ForStaff))]
public static partial class EditProduct
{
    public sealed partial record Command(ProductId Id, ProductName? Name, Category? Category);

    static IEnumerable<Violation> Validate(Command command) => command is { Name: null, Category: null }
        ? [new Violation("name", "Change the name, the category or both."), new Violation("category", "Change the name, the category or both.")]
        : [];

    static Decision<Product.Listed> Handle(Command command, [Load] Product.Listed product) => product.Edit(command.Name, command.Category);
}

/// <summary>
/// Half of a new order would be no order at all. So these are any number of decisions but one commit, where a plain list of them
/// is saved one by one.
/// </summary>
[Feature(Verb.Put, "/products/order", Group = typeof(ForStaff))]
public static partial class ArrangeProducts
{
    private const int Most = 200;

    public sealed partial record Command(NonEmpty<ProductId> Ids);

    static IEnumerable<Violation> Validate(Command command) => command.Ids.Count > Most || command.Ids.Distinct().Count() < command.Ids.Count
        ? [new Violation("ids", $"Must be at most {Most}, each of them once.")]
        : [];

    static AllOrNothing<Product> Handle(Command command, [Load<AnyOf>(Max = Most)] IReadOnlyList<Product> products)
    {
        if (products.Count < command.Ids.Count)
        {
            return new Error.NotFound("product");
        }

        var positions = command.Ids.Index().ToDictionary(item => item.Item, item => item.Index);
        return products.Select(product => product switch
        {
            Product.Listed listed => listed.MoveTo(positions[listed.Id]).As<Product>(),
            Product.SoldOut soldOut => soldOut.MoveTo(positions[soldOut.Id]).As<Product>(),
            Product.Discontinued => CatalogErrors.Discontinued,
        }).AllOrNothing();
    }
}

/// <summary>The policy of the group and this one must both agree.</summary>
[Feature(Verb.Post, "/products/{id}/restock", Group = typeof(ForStaff)), Require<ManagerForLargeAmounts>]
public static partial class Restock
{
    public sealed partial record Command(ProductId Id, Quantity Units);

    static Decision<Product.Listed> Handle(Command command, [Load] Product product) => product switch
    {
        Product.Listed listed => listed.Restock(command.Units),
        Product.SoldOut soldOut => soldOut.Restock(command.Units),
        Product.Discontinued => CatalogErrors.Discontinued,
    };
}

/// <summary>Deletes the row, where <see cref="DiscontinueProduct"/> leads to a state that remembers the product.</summary>
[Feature(Verb.Post, "/products/{id}/remove", Group = typeof(ForStaff))]
public static partial class RemoveProduct
{
    public sealed partial record Command(ProductId Id);

    static Decision<Removed<Product.Listed>> Handle(Command command, [Load] Product.Listed product) => product.Remove();
}

[Feature(Verb.Delete, "/products/{id}", Group = typeof(ForStaff))]
public static partial class DiscontinueProduct
{
    public sealed partial record Command(ProductId Id);

    static Decision<Product.Discontinued> Handle(Command command, [Load] Product product) => product switch
    {
        Product.Listed listed => listed.Discontinue(),
        Product.SoldOut soldOut => soldOut.Discontinue(),
        Product.Discontinued => CatalogErrors.Discontinued,
    };
}

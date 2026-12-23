using Microsoft.EntityFrameworkCore;
using Ryoiki;
using Shop.Billing;
using Shop.Catalog;
using Shop.Catalog.Contracts;
using Shop.Catalog.Features;
using Shop.Orders;
using Shop.Orders.Contracts;

namespace Shop.Host;

/// <summary>Creates the schemas and lists the first products. Can run again at any time.</summary>
public static class Database
{
    public static async Task Prepare(IServiceProvider services, CancellationToken cancellationToken = default)
    {
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<OrdersDb>().Database.MigrateAsync(cancellationToken);
        await scope.ServiceProvider.GetRequiredService<BillingDb>().Database.MigrateAsync(cancellationToken);
        await scope.ServiceProvider.GetRequiredService<CatalogDb>().Database.MigrateAsync(cancellationToken);

        // The same pipeline as an endpoint: validated values, one commit each, and an error instead of an exception.
        var import = scope.ServiceProvider.GetRequiredService<ImportProduct.Handler>();
        foreach (var product in Products())
        {
            var result = await import.Handle(product, cancellationToken);
            if (result.TryGetValue(out Error? error) && error is not Error.Conflict)
            {
                throw new InvalidOperationException($"{product.Sku} could not be imported. {error}");
            }
        }
    }

    private static IEnumerable<ImportProduct.Command> Products() =>
    [
        Product("BEAN-ETH", "Yirgacheffe beans, 250 g", Category.Coffee, 14.50m, 40),
        Product("BEAN-COL", "Huila beans, 250 g", Category.Coffee, 12.90m, 25),
        Product("BEAN-DECAF", "Decaf beans, 250 g", Category.Coffee, 13.20m, 3),
        Product("TEA-SENCHA", "Sencha, 100 g", Category.Tea, 11.00m, 30),
        Product("TEA-ASSAM", "Assam, 100 g", Category.Tea, 8.40m, 18),
        Product("GRINDER-01", "Hand grinder", Category.Equipment, 64.00m, 6),
        Product("DRIPPER-V60", "Ceramic dripper", Category.Equipment, 24.00m, 12),
        Product("KETTLE-CU", "Copper kettle", Category.Equipment, 119.00m, 1),
    ];

    private static ImportProduct.Command Product(string sku, string name, Category category, decimal price, int stock) => new(
        Valid(Sku.Parse(sku)), Valid(ProductName.Parse(name)), category, Valid(Money.Parse(price)), Valid(Quantity.Parse(stock)));

    private static T Valid<T>(Result<T> result) where T : notnull => result switch
    {
        T value => value,
        Error error => throw new InvalidOperationException(error.ToString()),
    };
}

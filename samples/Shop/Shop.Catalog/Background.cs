using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Ryoiki;
using Shop.Catalog.Contracts;
using Shop.Catalog.Domain;
using Shop.Orders.Contracts;

namespace Shop.Catalog;

[Service]
internal sealed class CatalogLookup(CatalogDb.Reads reads) : ICatalogLookup
{
    public Task<CatalogItem?> Find(Sku sku, CancellationToken cancellationToken) => reads.Products
        .Where(row => row.Sku == sku && row.State == nameof(Product.Listed))
        .Select(row => new CatalogItem(row.Sku, row.Name, row.Price!, row.Stock!.Value))
        .SingleOrDefaultAsync(cancellationToken);
}

/// <summary>
/// An order concerns several products, and each is saved on its own. So this handler queues a job for each, in the same
/// commit as the proof that it ran. Lines that were not taken from the catalog have no product to reserve.
/// </summary>
[On]
public static partial class ReserveOrderedProducts
{
    static async Task Handle(
        OrderPlaced placed, CatalogDb.Reads reads, IJobScheduler jobs, TimeProvider clock, CancellationToken cancellationToken)
    {
        var ordered = placed.Products.GroupBy(line => line.Sku).ToDictionary(line => line.Key, line => line.Sum(item => item.Quantity.Value));
        var skus = ordered.Keys.ToList();
        var products = await reads.Products.Where(row => skus.Contains(row.Sku))
            .Select(row => new { row.Id, row.Sku }).ToListAsync(cancellationToken);
        foreach (var product in products)
        {
            ReserveStock.Enqueue(jobs, new ReserveStock.Args(product.Id, placed.OrderId, ordered[product.Sku]), clock.GetUtcNow());
        }
    }
}

/// <summary>
/// Fails while there is not enough, and is retried. By then <see cref="ReorderStock"/> may have run. The order may also be
/// gone, and <see cref="ReleaseOrder"/> with it, so nobody would ever give the units back. That is why it asks first.
/// A product that is no longer sold does not come back, so there is no point in trying that again.
/// </summary>
[Job("reserve-stock")]
[OnError("product.discontinued", Reaction.GiveUp)]
public static partial class ReserveStock
{
    public sealed record Args(ProductId Product, OrderId Order, int Units);

    static async Task<Decision<Product>> Handle(
        Args args, [Load] Product product, IOrderLookup orders, TimeProvider clock, CancellationToken cancellationToken) =>
        !await orders.IsPlaced(args.Order, cancellationToken) ? ReleaseStock.Release(product, args.Order) : product switch
        {
            Product.Listed listed => listed.Reserve(args.Order, args.Units, clock.GetUtcNow()),
            Product.SoldOut => CatalogErrors.OutOfStock,
            Product.Discontinued => CatalogErrors.Discontinued,
        };

    static ReservationFailed GaveUp(Args args, Failure failure) => new(args.Order, args.Product, failure.Message);
}

[On]
public static partial class ReleaseCancelledOrder
{
    static void Handle(OrderCancelled cancelled, IJobScheduler jobs, TimeProvider clock) =>
        ReleaseOrder.Enqueue(jobs, new ReleaseOrder.Args(cancelled.OrderId), clock.GetUtcNow());
}

[On]
public static partial class ReleaseReplacedOrder
{
    static void Handle(OrderReplaced replaced, IJobScheduler jobs, TimeProvider clock) =>
        ReleaseOrder.Enqueue(jobs, new ReleaseOrder.Args(replaced.OrderId), clock.GetUtcNow());
}

/// <summary>
/// Looks for the products as late as possible: jobs start in order, so what the order reserved is there by now. A
/// reservation that is still being retried finds the order gone.
/// </summary>
[Job("release-order")]
public static partial class ReleaseOrder
{
    public sealed record Args(OrderId Order);

    static async Task Handle(
        Args args, CatalogDb.Reads reads, IJobScheduler jobs, TimeProvider clock, CancellationToken cancellationToken)
    {
        var products = await reads.Products
            .Where(row => row.Reservations.Any(reservation => reservation.Order == args.Order))
            .Select(row => row.Id).ToListAsync(cancellationToken);
        foreach (var product in products)
        {
            ReleaseStock.Enqueue(jobs, new ReleaseStock.Args(product, args.Order), clock.GetUtcNow());
        }
    }
}

[Job("release-stock")]
public static partial class ReleaseStock
{
    public sealed record Args(ProductId Product, OrderId Order);

    static Decision<Product> Handle(Args args, [Load] Product product) => Release(product, args.Order);

    /// <summary>Changes nothing if the order has reserved nothing.</summary>
    internal static Decision<Product> Release(Product product, OrderId order) => product switch
    {
        Product.Listed listed => listed.Release(order).As<Product>(),
        Product.SoldOut soldOut => soldOut.Release(order),
        Product.Discontinued discontinued => discontinued.Release().As<Product>(),
    };
}

/// <summary>
/// Runs every minute, once across all hosts. Each product is saved on its own, so one that is being sold right now does
/// not hold back the others and is taken by the next run.
/// </summary>
[Job("reorder-stock", Every = "00:01:00")]
public static partial class ReorderStock
{
    static LowOnStock Low(IOptions<ReorderOptions> options) => new(options.Value.Below);

    static SoldOutBefore Empty(TimeProvider clock) => new(clock.GetUtcNow());

    static IEnumerable<Decision<Product>> Handle(
        [Load<LowOnStock>(Max = 100)] IReadOnlyList<Product.Listed> low,
        [Load<SoldOutBefore>(Max = 100)] IReadOnlyList<Product.SoldOut> empty,
        IOptions<ReorderOptions> options) => Quantity.Parse(options.Value.Units) switch
        {
            Quantity units =>
                [.. low.Select(product => product.Restock(units).As<Product>()), .. empty.Select(product => product.Restock(units).As<Product>())],
            Error error => throw new InvalidOperationException($"Catalog:Reorder:Units is invalid. {error.Message}"),
        };
}

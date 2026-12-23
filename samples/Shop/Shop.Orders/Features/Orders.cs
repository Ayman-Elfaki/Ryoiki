using Microsoft.EntityFrameworkCore;
using Ryoiki;
using Shop.Auditing;
using Shop.Catalog.Contracts;
using Shop.Orders.Contracts;
using Shop.Orders.Domain;

namespace Shop.Orders.Features;

[Feature(Verb.Post, "/orders"), Require<SignedIn>]
public static partial class OpenOrder
{
    public sealed partial record Command(Address? ShipTo);

    public sealed record Response(OrderId Id);

    static Decision<Order.Draft> Handle(Command command, ICurrentUser user, TimeProvider clock) =>
        Order.Open(OrderId.New(), user.Id<CustomerId>(), command.ShipTo, clock.GetUtcNow());

    static Response Respond(Order.Draft order) => new(order.Id);
}

/// <summary>Adds a product at its current price, which it asks the catalog for through its contract.</summary>
[Feature(Verb.Post, "/orders/{id}/products"), Require<SignedIn>]
public static partial class AddProduct
{
    public sealed partial record Command(OrderId Id, Sku Sku, Quantity Quantity);

    static DraftOwnedBy Mine(Command command, ICurrentUser user) => new(command.Id, user.Id<CustomerId>());

    static async Task<Decision<Order.Draft>> Handle(
        Command command, [Load<DraftOwnedBy>] Order.Draft order, ICatalogLookup catalog, CancellationToken cancellationToken) =>
        await catalog.Find(command.Sku, cancellationToken) switch
        {
            null => new Error.NotFound("product"),
            var item when item.Stock < command.Quantity.Value => OrderErrors.OutOfStock,
            var item => order.Add(OrderLine.Create(OrderLineId.New(), item.Sku, command.Quantity, item.Price)),
        };
}

/// <summary>Adds lines in one go, at prices agreed elsewhere; the specification makes other people's orders look like they do not exist.</summary>
[Feature(Verb.Post, "/orders/{id}/lines"), Require<SignedIn>, Audited]
public static partial class AddLines
{
    public sealed partial record Command(OrderId Id, NonEmpty<Line> Lines);

    public sealed record Line(Sku Sku, Quantity Quantity, Money Price);

    static DraftOwnedBy Mine(Command command, ICurrentUser user) => new(command.Id, user.Id<CustomerId>());

    static Decision<Order.Draft> Handle(Command command, [Load<DraftOwnedBy>] Order.Draft order) =>
        command.Lines.Aggregate(
            order.Add(Create(command.Lines.First)),
            (decision, line) => ReferenceEquals(line, command.Lines.First) ? decision : decision.Then(next => next.Add(Create(line))));

    static OrderLine Create(Line line) => OrderLine.Create(OrderLineId.New(), line.Sku, line.Quantity, line.Price);
}

/// <summary>A policy about the loaded state. One class can serve several features, and is asked about every order they load.</summary>
public sealed class OwnsOrder
    : IPolicy<PlaceOrder.Command, Order.Draft>, IPolicy<RemoveLine.Command, Order.Draft>, IPolicy<MergeOrders.Command, Order.Draft>
{
    public ValueTask<bool> Allows(ICurrentUser user, PlaceOrder.Command message, Order.Draft state, CancellationToken cancellationToken) =>
        Owns(user, state);

    public ValueTask<bool> Allows(ICurrentUser user, RemoveLine.Command message, Order.Draft state, CancellationToken cancellationToken) =>
        Owns(user, state);

    public ValueTask<bool> Allows(ICurrentUser user, MergeOrders.Command message, Order.Draft state, CancellationToken cancellationToken) =>
        Owns(user, state);

    private static ValueTask<bool> Owns(ICurrentUser user, Order.Draft order) =>
        new(user.IsAuthenticated && user.Id<CustomerId>() == order.Customer);
}

[Feature(Verb.Delete, "/orders/{id}/lines/{sku}"), Require<OwnsOrder>]
public static partial class RemoveLine
{
    public sealed partial record Command(OrderId Id, Sku Sku);

    static Decision<Order.Draft> Handle(Command command, [Load<DraftContaining>] Order.Draft order) => order.Remove(command.Sku);
}

[Feature(Verb.Post, "/orders/{id}/place"), Require<OwnsOrder>, Audited]
public static partial class PlaceOrder
{
    public sealed partial record Command(OrderId Id);

    public sealed record Response(OrderId Id, DateTimeOffset PlacedAt);

    static Decision<Order.Placed> Handle(Command command, [Load] Order.Draft order, TimeProvider clock) =>
        order.Place(clock.GetUtcNow());

    static Response Respond(Order.Placed order) => new(order.Id, order.PlacedAt);
}

public sealed class OwnsPlacedOrder : IPolicy<RepeatOrder.Command, Order.Placed>, IPolicy<ChangeOrder.Command, Order.Placed>
{
    public ValueTask<bool> Allows(ICurrentUser user, RepeatOrder.Command message, Order.Placed state, CancellationToken cancellationToken) =>
        Owns(user, state);

    public ValueTask<bool> Allows(ICurrentUser user, ChangeOrder.Command message, Order.Placed state, CancellationToken cancellationToken) =>
        Owns(user, state);

    private static ValueTask<bool> Owns(ICurrentUser user, Order.Placed order) =>
        new(user.IsAuthenticated && user.Id<CustomerId>() == order.Customer);
}

/// <summary>Loads one order and creates another. The decision's ID says which of them is saved.</summary>
[Feature(Verb.Post, "/orders/{id}/repeat"), Require<OwnsPlacedOrder>]
public static partial class RepeatOrder
{
    public sealed partial record Command(OrderId Id);

    public sealed record Response(OrderId Id);

    static Decision<Order.Draft> Handle(Command command, [Load] Order.Placed order, TimeProvider clock) =>
        order.Copy(OrderId.New(), clock.GetUtcNow());

    static Response Respond(Order.Draft order) => new(order.Id);
}

/// <summary>Changes one order and creates another in one commit. The response is made from both new states.</summary>
[Feature(Verb.Post, "/orders/{id}/change"), Require<OwnsPlacedOrder>]
public static partial class ChangeOrder
{
    public sealed partial record Command(OrderId Id);

    public sealed record Response(OrderId Replaced, OrderId Id);

    static (Decision<Order.Cancelled>, Decision<Order.Draft>) Handle(Command command, [Load] Order.Placed order, TimeProvider clock)
    {
        var id = OrderId.New();
        return (order.Replace(id), order.Copy(id, clock.GetUtcNow()));
    }

    static Response Respond(Order.Cancelled replaced, Order.Draft draft) => new(replaced.Id, draft.Id);
}

/// <summary>Changes two orders in one commit: both or neither.</summary>
[Feature(Verb.Post, "/orders/{id}/merge"), Require<OwnsOrder>]
public static partial class MergeOrders
{
    public sealed partial record Command(OrderId Id, OrderId From);

    static IEnumerable<Violation> Validate(Command command) =>
        command.From == command.Id ? [new Violation("from", "Must be another order.")] : [];

    static (Decision<Order.Cancelled>, Decision<Order.Draft>) Handle(
        Command command, [Load(Key = nameof(Command.Id))] Order.Draft order, [Load(Key = nameof(Command.From))] Order.Draft other) =>
        (other.Merge(), order.Take(other));
}

[Feature(Verb.Get, "/orders/{id}"), Require<SignedIn>]
public static partial class GetOrder
{
    public sealed partial record Query(OrderId Id);

    /// <param name="Fulfilment">The state of the workflow that waits for the payment. It starts shortly after the order is placed.</param>
    public sealed record Response(
        OrderId Id, string State, IReadOnlyList<Line> Lines, DateTimeOffset? PlacedAt, string? Reason, string? Fulfilment);

    public sealed record Line(Sku Sku, Quantity Quantity, Money Price);

    static async Task<Result<Response>> Handle(
        Query query, ICurrentUser user, OrdersDb.Reads reads, CancellationToken cancellationToken)
    {
        var customer = user.Id<CustomerId>();
        var order = await reads.Orders
            .Where(row => row.Id == query.Id && row.Customer == customer)
            .Select(row => new Response(row.Id, row.State, row.Lines
                .OrderBy(line => line.Position)
                .Select(line => new Line(line.Sku, line.Quantity, line.Price)).ToList(),
                row.PlacedAt, row.Reason,
                reads.Fulfilments.Where(fulfilment => fulfilment.Id == row.Id).Select(fulfilment => fulfilment.State).FirstOrDefault()))
            .SingleOrDefaultAsync(cancellationToken);
        return order is not null ? order : new Error.NotFound("order");
    }
}

/// <summary>The customer's latest orders.</summary>
[Feature(Verb.Get, "/orders"), Require<SignedIn>]
public static partial class ListOrders
{
    public sealed partial record Query;

    public sealed record Response(IReadOnlyList<Item> Orders);

    public sealed record Item(OrderId Id, string State, int Lines, decimal Total, string? Reason, string? Fulfilment);

    static async Task<Response> Handle(Query query, ICurrentUser user, OrdersDb.Reads reads, CancellationToken cancellationToken)
    {
        var customer = user.Id<CustomerId>();
        var orders = await reads.Orders.Where(row => row.Customer == customer).OrderByDescending(row => row.Id).Take(50)
            .Select(row => new
            {
                row.Id,
                row.State,
                row.Reason,
                Lines = row.Lines.Select(line => new { line.Quantity, line.Price }).ToList(),
                Fulfilment = reads.Fulfilments.Where(fulfilment => fulfilment.Id == row.Id).Select(fulfilment => fulfilment.State).FirstOrDefault(),
            }).ToListAsync(cancellationToken);
        return new Response([.. orders.Select(order => new Item(
            order.Id, order.State, order.Lines.Count, order.Lines.Sum(line => line.Quantity.Value * line.Price.Value), order.Reason, order.Fulfilment))]);
    }
}

/// <summary>Queries can reuse specifications too.</summary>
[Feature(Verb.Get, "/orders/stale"), Require<SignedIn>]
public static partial class CountStaleOrders
{
    public sealed partial record Query(int Days, bool? Exact);

    public sealed record Response(int Count);

    static async Task<Response> Handle(Query query, OrdersDb.Reads reads, TimeProvider clock, CancellationToken cancellationToken) =>
        new(await reads.Orders.Where(new StaleDraft(clock.GetUtcNow().AddDays(-query.Days))).CountAsync(cancellationToken));
}

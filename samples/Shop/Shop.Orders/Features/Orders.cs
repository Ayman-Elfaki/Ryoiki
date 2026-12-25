using Microsoft.EntityFrameworkCore;
using Ryoiki;
using Ryoiki.EntityFrameworkCore;
using Shop.Auditing;
using Shop.Catalog.Contracts;
using Shop.Orders.Contracts;
using Shop.Orders.Domain;

namespace Shop.Orders.Features;

[Feature(Verb.Post, "/orders")]
public static partial class OpenOrder
{
    public sealed partial record Command(Address? ShipTo);

    public sealed record Response(OrderId Id);

    static Decision<Order.Draft> Handle(Command command, ICurrentUser user, IJobScheduler jobs, TimeProvider clock)
    {
        var (id, now) = (OrderId.New(), clock.GetUtcNow());
        RemindOfDraft.Enqueue(jobs, new RemindOfDraft.Args(id), now + RemindOfDraft.Patience);
        return Order.Open(id, user.Id<CustomerId>(), command.ShipTo, now);
    }

    static Created<Response> Respond(Order.Draft order) => new($"/orders/{order.Id}", new(order.Id));
}

/// <summary>
/// The caller picks the ID, so asking again after an answer got lost does not open a second order. The draft may be null, because
/// it may not exist yet.
/// </summary>
[Feature(Verb.Put, "/orders/{id}")]
public static partial class SaveDraft
{
    public sealed partial record Command(OrderId Id, Address? ShipTo);

    static Decision<Order.Draft> Handle(Command command, [Load] Order.Draft? order, ICurrentUser user, TimeProvider clock) =>
        order is null ? Order.Open(command.Id, user.Id<CustomerId>(), command.ShipTo, clock.GetUtcNow())
        : order.Customer == user.Id<CustomerId>() ? order.SendTo(command.ShipTo)
        : new Error.NotFound("order");
}

/// <summary>
/// Adds a product at its current price, which it asks the catalog for through its contract. If it is refused, the reminder stays where it
/// is, because it is moved in the same commit.
/// </summary>
[Feature(Verb.Post, "/orders/{id}/products")]
public static partial class AddProduct
{
    public sealed partial record Command(OrderId Id, Sku Sku, Quantity Quantity);

    static DraftOwnedBy Mine(Command command, ICurrentUser user) => new(command.Id, user.Id<CustomerId>());

    static async Task<Decision<Order.Draft>> Handle(
        Command command, [Load<DraftOwnedBy>] Order.Draft order, ICatalogLookup catalog, IJobScheduler jobs, TimeProvider clock,
        CancellationToken cancellationToken)
    {
        RemindOfDraft.Reschedule(jobs, order.Id, clock.GetUtcNow() + RemindOfDraft.Patience);
        return await catalog.Find(command.Sku, cancellationToken) switch
        {
            null => new Error.NotFound("product"),
            var item when item.Stock < command.Quantity.Value => OrderErrors.OutOfStock,
            var item => order.Add(OrderLine.Create(OrderLineId.New(), item.Sku, command.Quantity, item.Price)),
        };
    }
}

/// <summary>Adds lines in one go, at prices agreed elsewhere; the specification makes other people's orders look like they do not exist.</summary>
[Feature(Verb.Post, "/orders/{id}/lines"), Audited]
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

/// <summary>
/// A policy about the loaded state. It does not look at the message, so it serves every feature, and is asked about each order
/// that one of them loads.
/// </summary>
public sealed class OwnsOrder : IPolicy<object, Order.Draft>, IPolicy<object, Order.Placed>
{
    public ValueTask<bool> Allows(ICurrentUser user, object message, Order.Draft state, CancellationToken cancellationToken) =>
        new(Is(user, state.Customer));

    public ValueTask<bool> Allows(ICurrentUser user, object message, Order.Placed state, CancellationToken cancellationToken) =>
        new(Is(user, state.Customer));

    private static bool Is(ICurrentUser user, CustomerId customer) => user.IsAuthenticated && user.Id<CustomerId>() == customer;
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
    public sealed partial record Command([Traced] OrderId Id);

    public sealed record Response(OrderId Id, DateTimeOffset PlacedAt);

    static Decision<Order.Placed> Handle(Command command, [Load] Order.Draft order, IJobScheduler jobs, TimeProvider clock)
    {
        RemindOfDraft.Cancel(jobs, order.Id);
        return order.Place(clock.GetUtcNow());
    }

    static Response Respond(Order.Placed order) => new(order.Id, order.PlacedAt);
}

/// <summary>Loads one order and creates another. The decision's ID says which of them is saved.</summary>
[Feature(Verb.Post, "/orders/{id}/repeat"), Require<OwnsOrder>]
public static partial class RepeatOrder
{
    public sealed partial record Command(OrderId Id);

    public sealed record Response(OrderId Id);

    static Decision<Order.Draft> Handle(Command command, [Load] Order.Placed order, TimeProvider clock) =>
        order.Copy(OrderId.New(), clock.GetUtcNow());

    static Response Respond(Order.Draft order) => new(order.Id);
}

/// <summary>Changes one order and creates another in one commit. The response is made from both new states.</summary>
[Feature(Verb.Post, "/orders/{id}/change"), Require<OwnsOrder>]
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

[Feature(Verb.Get, "/orders/{id}")]
public static partial class GetOrder
{
    public sealed partial record Query(OrderId Id);

    /// <param name="Fulfilment">The state of the workflow that waits for the payment. It starts shortly after the order is placed.</param>
    /// <param name="Steps">How it got there.</param>
    public sealed record Response(
        OrderId Id, string State, IReadOnlyList<Line> Lines, DateTimeOffset? PlacedAt, string? Reason, string? Fulfilment, IReadOnlyList<Step> Steps);

    public sealed record Line(Sku Sku, Quantity Quantity, Money Price);

    /// <param name="Cause">The event or timeout that led to the state.</param>
    public sealed record Step(string State, string? Cause, DateTimeOffset At);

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
                reads.Fulfilments.Where(fulfilment => fulfilment.Id == row.Id).Select(fulfilment => fulfilment.State).FirstOrDefault(), Array.Empty<Step>()))
            .SingleOrDefaultAsync(cancellationToken);
        return order is null ? new Error.NotFound("order") : order with
        {
            Steps = await reads.FulfilmentHistory.Where(step => step.WorkflowId == query.Id).OrderBy(step => step.Version)
                .Select(step => new Step(step.ToState, step.Trigger, step.At)).ToListAsync(cancellationToken),
        };
    }
}

/// <summary>The customer's latest orders, or only those that go to a city.</summary>
[Feature(Verb.Get, "/orders")]
public static partial class ListOrders
{
    public sealed partial record Query(Cursor? Cursor, string? City = null, int Size = 20);

    public sealed record Item(OrderId Id, string State, int Lines, decimal Total, string? City, string? Reason, string? Fulfilment);

    static Task<Result<Page<Item>>> Handle(Query query, ICurrentUser user, OrdersDb.Reads reads, CancellationToken cancellationToken)
    {
        var customer = user.Id<CustomerId>();
        var orders = reads.Orders.Where(row => row.Customer == customer);
        if (query.City is { } city)
        {
            orders = orders.Where(row => row.ShipTo!.City == city);
        }

        return orders.OrderByDescending(row => row.Id).ToPage(
            query.Cursor,
            query.Size,
            row => new Item(
                row.Id,
                row.State,
                row.Lines.Count,
                row.Lines.Sum(line => line.Quantity.Value * line.Price.Value),
                row.ShipTo!.City,
                row.Reason,
                reads.Fulfilments.Where(fulfilment => fulfilment.Id == row.Id).Select(fulfilment => fulfilment.State).FirstOrDefault()),
            cancellationToken: cancellationToken);
    }
}

/// <summary>Queries can reuse specifications too.</summary>
[Feature(Verb.Get, "/orders/stale")]
public static partial class CountStaleOrders
{
    public sealed partial record Query(int Days, bool? Exact);

    public sealed record Response(int Count);

    static async Task<Response> Handle(Query query, OrdersDb.Reads reads, TimeProvider clock, CancellationToken cancellationToken) =>
        new(await reads.Orders.Where(new StaleDraft(clock.GetUtcNow().AddDays(-query.Days))).CountAsync(cancellationToken));
}

using Ryoiki;
using Shop.Orders.Contracts;

namespace Shop.Orders.Domain;

[Id]
public readonly partial record struct OrderLineId;

[Entity]
public sealed partial record OrderLine(OrderLineId Id, Sku Sku, Quantity Quantity, Money Price)
{
    public static OrderLine Create(OrderLineId id, Sku sku, Quantity quantity, Money price) => new(id, sku, quantity, price);
}

/// <summary>Where to send an order. It has columns of its own, because the list of orders looks for a city. Without them it would be JSON.</summary>
[Columns]
public sealed record Address(string Street, string City);

public static class OrderErrors
{
    public static readonly DomainError Empty = new("order.empty", "An order needs at least one line.");

    public static readonly DomainError OutOfStock = new("order.out_of_stock", "There are not enough units left.");

    public static readonly DomainError TooManyLines = new("order.too_many_lines", "An order can have at most 50 lines.");
}

[Aggregate]
public closed partial record Order(OrderId Id)
{
    public static Decision<Draft> Open(OrderId id, CustomerId customer, Address? shipTo, DateTimeOffset at) =>
        new Draft(id, customer, [], shipTo, at);

    public sealed partial record Draft(
        OrderId Id, CustomerId Customer, EntityList<OrderLine> Lines, Address? ShipTo, DateTimeOffset OpenedAt) : Order(Id)
    {
        public Decision<Draft> Add(OrderLine line) =>
            Lines.Count >= 50 ? OrderErrors.TooManyLines : this with { Lines = Lines.With(line) };

        public Decision<Draft> Remove(Sku sku) => this with { Lines = [.. Lines.Where(line => line.Sku != sku)] };

        public Decision<Draft> SendTo(Address? address) => this with { ShipTo = address };

        /// <summary>Adds the lines of another draft, as new ones, because the old ones belong to the other.</summary>
        public Decision<Draft> Take(Draft other) => other.Lines.Aggregate(
            (Decision<Draft>)this,
            (decision, line) => decision.Then(next => next.Add(OrderLine.Create(OrderLineId.New(), line.Sku, line.Quantity, line.Price))));

        /// <summary>An order that is not placed yet follows the catalog.</summary>
        public Decision<Draft> Reprice(Sku sku, Money price) =>
            this with { Lines = [.. Lines.Select(line => line.Sku == sku ? line with { Price = price } : line)] };

        public Decision<Cancelled> Merge() => new Cancelled(Id, Customer, "merged");

        public Decision<Placed> Place(DateTimeOffset at) => NonEmpty.From(Lines) is { } lines
            ? new Placed(Id, Customer, lines, ShipTo, at).Raise(new OrderPlaced(
                Id, Customer, Pricing.Total(lines), NonEmpty.From(lines.Select(line => new OrderedProduct(line.Sku, line.Quantity)))!, at))
            : OrderErrors.Empty;

        public Decision<Cancelled> Expire() => new Cancelled(Id, Customer, "expired");
    }

    public sealed partial record Placed(
        OrderId Id, CustomerId Customer, NonEmpty<OrderLine> Lines, Address? ShipTo, DateTimeOffset PlacedAt) : Order(Id)
    {
        public Decision<Cancelled> Cancel(string reason) =>
            new Cancelled(Id, Customer, reason).Raise(new OrderCancelled(Id, reason));

        public Decision<Cancelled> Replace(OrderId by) =>
            new Cancelled(Id, Customer, "replaced").Raise(new OrderReplaced(Id, by));

        /// <summary>A new draft with the same lines, as new ones, because the old ones belong to this order.</summary>
        public Decision<Draft> Copy(OrderId id, DateTimeOffset at) => Lines.Aggregate(
            Open(id, Customer, ShipTo, at),
            (decision, line) => decision.Then(next => next.Add(OrderLine.Create(OrderLineId.New(), line.Sku, line.Quantity, line.Price))));
    }

    public sealed partial record Cancelled(OrderId Id, CustomerId Customer, string Reason) : Order(Id);
}

/// <summary>A domain service: pure, so it needs no injection.</summary>
[Service]
public static partial class Pricing
{
    public static Money Total(NonEmpty<OrderLine> lines) =>
        Money.Parse(lines.Sum(line => line.Price.Value * line.Quantity.Value)) switch
        {
            Money total => total,
            Error error => throw new InvalidOperationException(error.Message),
        };
}

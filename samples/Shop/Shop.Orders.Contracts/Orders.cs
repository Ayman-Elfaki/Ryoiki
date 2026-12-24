using Ryoiki;

namespace Shop.Orders.Contracts;

[Id]
public readonly partial record struct OrderId;

[Id]
public readonly partial record struct CustomerId;

[Value<string>(MaxLength = 32, Pattern = "^[A-Z0-9-]+$")]
public sealed partial record Sku
{
    static partial void Normalize(ref string value) => value = value.ToUpperInvariant();
}

[Value<int>(Min = 1, Max = 999)]
public sealed partial record Quantity;

/// <summary>An amount of money in the shop's only currency.</summary>
[Value<decimal>(Min = 0)]
public sealed partial record Money
{
    static partial void Check(decimal value, ref string? problem)
    {
        if (decimal.Round(value, 2) != value)
        {
            problem = "Must not have more than two decimals.";
        }
    }
}

/// <summary>
/// Says what was ordered since version 2, so that the catalog can set it aside. The <c>Key</c> keeps the events of one order in their
/// order, although several are handled at once.
/// </summary>
[Event("orders.order-placed", Version = 2, Key = nameof(OrderId))]
public sealed partial record OrderPlaced(
    [Traced] OrderId OrderId, CustomerId Customer, Money Total, NonEmpty<OrderedProduct> Products, DateTimeOffset At);

public sealed record OrderedProduct(Sku Sku, Quantity Quantity);

/// <summary>
/// Nothing raises version 1 any more, but events saved before an upgrade are still on their way. Whoever handled them
/// keeps doing so until they are gone.
/// </summary>
[Event("orders.order-placed", Key = nameof(OrderId))]
public sealed partial record OrderPlacedV1(OrderId OrderId, CustomerId Customer, Money Total, DateTimeOffset At);

[Event("orders.order-cancelled", Key = nameof(OrderId))]
public sealed partial record OrderCancelled(OrderId OrderId, string Reason);

/// <summary>The customer changed their mind and continues with a new draft.</summary>
[Event("orders.order-replaced", Key = nameof(OrderId))]
public sealed partial record OrderReplaced(OrderId OrderId, OrderId By);

/// <summary>A placed order has waited a while for its payment, and will not wait much longer.</summary>
[Event("orders.payment-due-soon", Key = nameof(OrderId))]
public sealed partial record PaymentDueSoon(OrderId OrderId);

/// <summary>Nobody paid for a placed order in time.</summary>
[Event("orders.payment-overdue", Key = nameof(OrderId))]
public sealed partial record PaymentOverdue(OrderId OrderId);

/// <summary>What other modules may ask the orders module directly.</summary>
public interface IOrderLookup
{
    Task<bool> Exists(OrderId id, CancellationToken cancellationToken);

    /// <summary>False once the order was cancelled or replaced.</summary>
    Task<bool> IsPlaced(OrderId id, CancellationToken cancellationToken);

    Task<bool> IsOwnedBy(OrderId id, CustomerId customer, CancellationToken cancellationToken);
}

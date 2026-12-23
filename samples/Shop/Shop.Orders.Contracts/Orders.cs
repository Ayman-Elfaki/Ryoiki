using Ryoiki;

namespace Shop.Orders.Contracts;

[Id]
public readonly partial record struct OrderId;

[Id]
public readonly partial record struct CustomerId;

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

[Event("orders.order-placed")]
public sealed partial record OrderPlaced(OrderId OrderId, CustomerId Customer, Money Total, DateTimeOffset At);

[Event("orders.order-cancelled")]
public sealed partial record OrderCancelled(OrderId OrderId, string Reason);

/// <summary>Nobody paid for a placed order in time.</summary>
[Event("orders.payment-overdue")]
public sealed partial record PaymentOverdue(OrderId OrderId);

/// <summary>What other modules may ask the orders module directly.</summary>
public interface IOrderLookup
{
    Task<bool> Exists(OrderId id, CancellationToken cancellationToken);
}

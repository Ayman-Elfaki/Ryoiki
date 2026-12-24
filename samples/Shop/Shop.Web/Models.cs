using Ryoiki;
using Shop.Catalog.Contracts;
using Shop.Orders.Contracts;

namespace Shop.Web;

// What the shop answers. IDs and values are the types of the contracts, so they are checked again on arrival.


public sealed record ProductItem(
    ProductId Id, Sku Sku, ProductName Name, Category Category, Money Price, int Stock, bool IsLow, long Version, DateTimeOffset ChangedAt);

public sealed record Opened(OrderId Id);

public sealed record Replaced(OrderId Id);


public sealed record OrderItem(OrderId Id, string State, int Lines, decimal Total, string? Reason, string? Fulfilment);

public sealed record OrderDetails(
    OrderId Id, string State, IReadOnlyList<OrderLine> Lines, DateTimeOffset? PlacedAt, string? Reason, string? Fulfilment, IReadOnlyList<WorkflowStep> Steps)
{
    public decimal Total => Lines.Sum(line => line.Total);
}

public sealed record OrderLine(Sku Sku, Quantity Quantity, Money Price)
{
    public decimal Total => Quantity.Value * Price.Value;
}

public sealed record WorkflowStep(string State, string? Cause, DateTimeOffset At);

public sealed record PaymentList(IReadOnlyList<PaymentItem> Payments);

public sealed record PaymentItem(Guid Id, Money Amount, DateTimeOffset At);

public sealed record AuditItem(string Feature, string Message, bool Succeeded, Guid? By);

public sealed record ShopClock(DateTimeOffset Now, TimeSpan Ahead);

public sealed record WorkQueue(string Module, string Name, int Waiting, int Done, int Dead, IReadOnlyList<WorkItem> Latest);

public sealed record WorkItem(
    Guid Id, string Name, string State, int Attempts, DateTimeOffset CreatedAt, DateTimeOffset DueAt, string? Failure, string? TraceId);

/// <param name="Path">Where the dead work of its module and kind is.</param>
public sealed record DeadWorkGroup(string Module, string Path, DeadGroup Group)
{
    public string Key => $"{Path} {Group.Name} {Group.Kind}";
}

public sealed record ModuleSchedule(string Module, Schedule Schedule)
{
    public string Path => $"/ops/{Module}/schedules/{Uri.EscapeDataString(Schedule.Job)}";
}

public sealed record DeliveredEvent(DateTimeOffset At, string Name, int Version, string Payload, string Outcome, string? Reason);

public sealed record OldEvent(OrderId Order);

public static class Display
{
    public static string Euro(this decimal amount) => $"€{amount:0.00}";

    public static string Euro(this Money amount) => amount.Value.Euro();

    /// <summary>The end of an ID. Its start is the time it was made and looks the same for neighbours.</summary>
    public static string Short(this OrderId id) => id.ToString()![^6..];
}

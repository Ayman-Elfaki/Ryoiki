using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Ryoiki;
using Shop.Billing.Contracts;
using Shop.Orders.Contracts;
using Shop.Orders.Domain;

namespace Shop.Orders;

[Service]
internal sealed class OrderLookup(OrdersDb.Reads reads) : IOrderLookup
{
    public Task<bool> Exists(OrderId id, CancellationToken cancellationToken) =>
        reads.Orders.AnyAsync(row => row.Id == id, cancellationToken);
}

[Job("expire-drafts", Cron = "0 3 * * *")]
public static partial class ExpireDrafts
{
    static StaleDraft Stale(TimeProvider clock) => new(clock.GetUtcNow().AddDays(-30));

    static IEnumerable<Decision<Order.Cancelled>> Handle([Load<StaleDraft>(Max = 100)] IReadOnlyList<Order.Draft> drafts) =>
        drafts.Select(draft => draft.Expire());
}

/// <summary>A queued job, scheduled by the event handler below in the same transaction.</summary>
[Job("send-receipt")]
public static partial class SendReceipt
{
    public sealed record Args(OrderId Order, CustomerId Customer);

    static void Handle(Args args, ILoggerFactory loggers) =>
        loggers.CreateLogger("Shop.Receipts").LogInformation("Receipt for {Order} sent to {Customer}.", args.Order, args.Customer);
}

[On]
public static partial class ScheduleReceipt
{
    static void Handle(OrderPlaced placed, IJobScheduler jobs, TimeProvider clock) =>
        SendReceipt.Enqueue(jobs, new SendReceipt.Args(placed.OrderId, placed.Customer), clock.GetUtcNow());
}

/// <summary>Waits for the payment of a placed order, and gives up after three days.</summary>
[Workflow]
public closed partial record Fulfilment(OrderId Id)
{
    [On]
    public static Decision<AwaitingPayment> Begin(OrderPlaced placed) => new AwaitingPayment(placed.OrderId, placed.Total);

    public sealed partial record AwaitingPayment(OrderId Id, Money Due) : Fulfilment(Id)
    {
        [On]
        public Decision<Completed> Pay(PaymentReceived payment) => payment.Amount >= Due
            ? new Completed(Id, payment.Amount)
            : new DomainError("payment.too_low", $"{Due} is due.");

        [On(After = "3.00:00:00")]
        public Decision<Abandoned> GiveUp() => new Abandoned(Id);
    }

    public sealed partial record Completed(OrderId Id, Money Paid) : Fulfilment(Id);

    public sealed partial record Abandoned(OrderId Id) : Fulfilment(Id);
}

/// <summary>Cancelling stays in the orders module because the workflow only changes itself.</summary>
[Feature]
public static partial class CancelOrder
{
    public sealed partial record Command(OrderId Id, string Reason);

    static Decision<Order.Cancelled> Handle(Command command, [Load] Order.Placed order) => order.Cancel(command.Reason);
}

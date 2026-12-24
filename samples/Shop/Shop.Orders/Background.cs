using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Ryoiki;
using Shop.Billing.Contracts;
using Shop.Catalog.Contracts;
using Shop.Orders.Contracts;
using Shop.Orders.Domain;

namespace Shop.Orders;

[Service]
internal sealed class OrderLookup(OrdersDb.Reads reads) : IOrderLookup
{
    public Task<bool> Exists(OrderId id, CancellationToken cancellationToken) =>
        reads.Orders.AnyAsync(row => row.Id == id, cancellationToken);

    public Task<bool> IsPlaced(OrderId id, CancellationToken cancellationToken) =>
        reads.Orders.AnyAsync(row => row.Id == id && row.State == nameof(Order.Placed), cancellationToken);

    public Task<bool> IsOwnedBy(OrderId id, CustomerId customer, CancellationToken cancellationToken) =>
        reads.Orders.AnyAsync(row => row.Id == id && row.Customer == customer, cancellationToken);
}

[Job("expire-drafts", Cron = "0 3 * * *")]
public static partial class ExpireDrafts
{
    static StaleDraft Stale(TimeProvider clock) => new(clock.GetUtcNow().AddDays(-30));

    static IEnumerable<Decision<Order.Cancelled>> Handle([Load<StaleDraft>(Max = 100)] IReadOnlyList<Order.Draft> drafts) =>
        drafts.Select(draft => draft.Expire());
}

/// <summary>
/// Waits until nothing has been added to a new draft for a day. Adding a product moves it, and placing the order cancels it. After another day
/// the customer has probably decided, so if nobody worked for that long there is no point in it any more.
/// </summary>
[Job("remind-of-draft", Key = nameof(Args.Order), ExpiresAfter = "1.00:00:00")]
public static partial class RemindOfDraft
{
    public static readonly TimeSpan Patience = TimeSpan.FromDays(1);

    public sealed record Args(OrderId Order);

    static void Handle(Args args, [Load] Order? order, ILoggerFactory loggers)
    {
        // It may be gone in another way, such as into another draft.
        if (order is Order.Draft { Customer: var customer })
        {
            loggers.CreateLogger("Shop.Receipts").LogInformation("Reminded {Customer} of the draft {Order}.", customer, args.Order);
        }
    }
}

/// <summary>
/// Any number of drafts may hold the product, and an event handler commits all or nothing. So it leaves them to a job.
/// </summary>
[On]
public static partial class FollowPriceChange
{
    static void Handle(PriceChanged changed, IJobScheduler jobs, TimeProvider clock) =>
        RepriceDrafts.Enqueue(jobs, new RepriceDrafts.Args(changed.Sku, changed.Price), clock.GetUtcNow());
}

/// <summary>
/// Finds only drafts that still have another price. A full batch means there may be more, so it runs again. There may be very
/// many, and payments must not wait for them, so it has a queue of its own, and more time than other jobs. That queue still runs one at a
/// time: of two new prices for a product, the later one has to win.
/// </summary>
[Job("reprice-drafts", Queue = "bulk", Timeout = "00:05:00")]
public static partial class RepriceDrafts
{
    private const int Batch = 100;

    public sealed record Args(Sku Sku, Money Price);

    static IEnumerable<Decision<Order.Draft>> Handle(
        Args args, [Load<DraftAtAnotherPrice>(Max = Batch)] IReadOnlyList<Order.Draft> drafts, IJobScheduler jobs, TimeProvider clock)
    {
        if (drafts.Count == Batch)
        {
            Enqueue(jobs, args, clock.GetUtcNow());
        }

        return drafts.Select(draft => draft.Reprice(args.Sku, args.Price));
    }
}

/// <summary>
/// A queued job, scheduled by the event handler below in the same transaction. After a rush many are due at once, and the mail server prefers
/// a few large deliveries to many small ones. <c>Program</c> says how many it accepts in a minute.
/// </summary>
[Job("send-receipt", Batch = 50, Queue = "mail")]
public static partial class SendReceipt
{
    public sealed record Args([Traced] OrderId Order, CustomerId Customer);

    static void Handle(IReadOnlyList<Args> batch, ILoggerFactory loggers)
    {
        foreach (var (order, customer) in batch)
        {
            loggers.CreateLogger("Shop.Receipts").LogInformation("Receipt for {Order} sent to {Customer}.", order, customer);
        }
    }
}

[On]
public static partial class ScheduleReceipt
{
    static void Handle(OrderPlaced placed, IJobScheduler jobs, TimeProvider clock) =>
        SendReceipt.Enqueue(jobs, new SendReceipt.Args(placed.OrderId, placed.Customer), clock.GetUtcNow());
}

/// <summary>The same for orders placed before the upgrade. Their customers want a receipt too.</summary>
[On]
public static partial class ScheduleReceiptV1
{
    static void Handle(OrderPlacedV1 placed, IJobScheduler jobs, TimeProvider clock) =>
        SendReceipt.Enqueue(jobs, new SendReceipt.Args(placed.OrderId, placed.Customer), clock.GetUtcNow());
}

/// <summary>
/// Waits for the payment of a placed order, sends a reminder after two days, and gives up after three. The page of the order shows its steps.
/// A month after its end it is deleted. One that is paid has not ended, because the customer can still change the order.
/// The payments themselves are kept by the billing module.
/// </summary>
[Workflow(History = true, KeepEnded = "30.00:00:00")]
public closed partial record Fulfilment(OrderId Id)
{
    [On]
    public static Decision<AwaitingPayment> Begin(OrderPlaced placed) => Await(placed.OrderId, placed.Total, placed.At);

    [On]
    public static Decision<AwaitingPayment> BeginV1(OrderPlacedV1 placed) => Await(placed.OrderId, placed.Total, placed.At);

    private static AwaitingPayment Await(OrderId id, Money due, DateTimeOffset placedAt) => new(id, due, placedAt.AddDays(2));

    public sealed partial record AwaitingPayment(OrderId Id, Money Due, DateTimeOffset? RemindAt) : Fulfilment(Id)
    {
        /// <summary>
        /// The payment may arrive before the order, so it waits if there is no workflow yet. If there is none any more, it ends as dead work,
        /// because someone has to return the money.
        /// </summary>
        [On(IfMissing = Otherwise.Fail)]
        public Decision<Completed> Pay(PaymentReceived payment) => payment.Amount >= Due
            ? new Completed(Id, payment.Amount)
            : new DomainError("payment.too_low", $"{Due} is due.");

        /// <summary>
        /// The event names two orders, so <c>Key</c> says which of them this workflow is about. If it has given up just before the customer
        /// changed the order, there is nothing left to do.
        /// </summary>
        [On(Key = nameof(OrderReplaced.OrderId), IfMissing = Otherwise.Fail, IfLate = Otherwise.Ignore)]
        public Decision<Superseded> Replace(OrderReplaced replaced) => new Superseded(Id, replaced.By);

        /// <summary>Stays in the same state, so the three days go on.</summary>
        [On(At = nameof(RemindAt))]
        public Decision<AwaitingPayment> Remind() => (this with { RemindAt = null }).Raise(new PaymentDueSoon(Id));

        [On(After = "3.00:00:00")]
        public Decision<Abandoned> GiveUp() => new Abandoned(Id).Raise(new PaymentOverdue(Id));
    }

    public sealed partial record Completed(OrderId Id, Money Paid) : Fulfilment(Id)
    {
        [On(Key = nameof(OrderReplaced.OrderId))]
        public Decision<RefundDue> Replace(OrderReplaced replaced) => new RefundDue(Id, Paid);
    }

    public sealed partial record Superseded(OrderId Id, OrderId By) : Fulfilment(Id)
    {
        /// <summary>Events of two modules arrive in any order, so the payment can be the last to come.</summary>
        [On]
        public Decision<RefundDue> Pay(PaymentReceived payment) => new RefundDue(Id, payment.Amount);
    }

    public sealed partial record RefundDue(OrderId Id, Money Paid) : Fulfilment(Id);

    public sealed partial record Abandoned(OrderId Id) : Fulfilment(Id);
}

[On]
public static partial class SendReminder
{
    static void Handle(PaymentDueSoon due, ILoggerFactory loggers) =>
        loggers.CreateLogger("Shop.Receipts").LogInformation("Reminder for {Order} sent.", due.OrderId);
}

/// <summary>The catalog has given up, so someone has to talk to the customer.</summary>
[On]
public static partial class ReportFailedReservation
{
    static void Handle(ReservationFailed failed, ILoggerFactory loggers) =>
        loggers.CreateLogger("Shop.Receipts").LogWarning("Order {Order} cannot be delivered as it is: {Reason}", failed.OrderId, failed.Reason);
}

/// <summary>A workflow only changes itself, so it says what happened and this handler cancels the order.</summary>
[On]
public static partial class CancelUnpaidOrder
{
    static Decision<Order.Cancelled> Handle(PaymentOverdue overdue, [Load] Order.Placed order) => order.Cancel("not paid");
}

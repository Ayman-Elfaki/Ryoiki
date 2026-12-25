using Microsoft.EntityFrameworkCore;
using Ryoiki;
using Ryoiki.EntityFrameworkCore;
using Shop.Billing.Contracts;
using Shop.Orders.Contracts;

namespace Shop.Billing;

[Module("billing")]
public static partial class BillingModule;

public sealed partial class BillingDb(DbContextOptions<BillingDb> options) : ModuleDbContext(options);

[Id]
public readonly partial record struct PaymentId;

[Aggregate]
public closed partial record Payment(PaymentId Id)
{
    public static Decision<Received> Receive(PaymentId id, OrderId order, Money amount, DateTimeOffset at) =>
        new Received(id, order, amount, at).Raise(new PaymentReceived(order, amount));

    public sealed partial record Received(PaymentId Id, OrderId Order, Money Amount, DateTimeOffset At) : Payment(Id);
}

/// <summary>Nobody wants to pay twice because an answer got lost, so a client sends the same key when it tries again.</summary>
[Feature(Verb.Post, "/payments", Idempotent = true), Require<SignedIn>]
public static partial class ReceivePayment
{
    public sealed partial record Command(OrderId Order, Money Amount);

    public sealed record Response(PaymentId Id);

    // Asks the orders module through its contract, never through its tables.
    static async Task<Decision<Payment.Received>> Handle(
        Command command, IOrderLookup orders, TimeProvider clock, CancellationToken cancellationToken) =>
        await orders.Exists(command.Order, cancellationToken)
            ? Payment.Receive(PaymentId.New(), command.Order, command.Amount, clock.GetUtcNow())
            : new Error.NotFound("order");

    static Response Respond(Payment.Received payment) => new(payment.Id);
}

/// <summary>A policy is a service like any other, so it can ask another module through its contract.</summary>
public sealed class OwnsPaidOrder(IOrderLookup orders) : IPolicy<ListPayments.Query>
{
    public async ValueTask<bool> Allows(ICurrentUser user, ListPayments.Query message, CancellationToken cancellationToken) =>
        user.IsAuthenticated && await orders.IsOwnedBy(message.Order, user.Id<CustomerId>(), cancellationToken);
}

[Feature(Verb.Get, "/payments"), Require<OwnsPaidOrder>]
public static partial class ListPayments
{
    public sealed partial record Query(OrderId Order);

    public sealed record Response(IReadOnlyList<Item> Payments);

    public sealed record Item(PaymentId Id, Money Amount, DateTimeOffset At);

    static async Task<Response> Handle(Query query, BillingDb.Reads reads, CancellationToken cancellationToken) =>
        new(await reads.Payments.Where(row => row.Order == query.Order).OrderBy(row => row.Id)
            .Select(row => new Item(row.Id, row.Amount, row.At)).ToListAsync(cancellationToken));
}

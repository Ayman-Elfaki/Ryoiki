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

[Feature(Verb.Post, "/payments"), Require<SignedIn>]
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

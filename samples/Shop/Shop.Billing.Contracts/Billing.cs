using Ryoiki;
using Shop.Orders.Contracts;

namespace Shop.Billing.Contracts;

[Event("billing.payment-received")]
public sealed partial record PaymentReceived(OrderId OrderId, Money Amount);

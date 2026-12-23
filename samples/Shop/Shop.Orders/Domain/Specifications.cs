using System.Linq.Expressions;
using Ryoiki;
using Shop.Orders.Contracts;

namespace Shop.Orders.Domain;

[Specification]
public sealed partial record DraftOwnedBy(OrderId Id, CustomerId Customer)
{
    private Expression<Func<Order.Draft, bool>> Criteria() => order => order.Id == Id && order.Customer == Customer;
}

[Specification]
public sealed partial record DraftContaining(OrderId Id, Sku Sku)
{
    private Expression<Func<Order.Draft, bool>> Criteria() =>
        order => order.Id == Id && order.Lines.Any(line => line.Sku == Sku);
}

[Specification]
public sealed partial record StaleDraft(DateTimeOffset Before)
{
    private Expression<Func<Order.Draft, bool>> Criteria() => order => order.OpenedAt < Before;
}

[Specification]
public sealed partial record DraftAtAnotherPrice(Sku Sku, Money Price)
{
    private Expression<Func<Order.Draft, bool>> Criteria() =>
        order => order.Lines.Any(line => line.Sku == Sku && line.Price != Price);
}

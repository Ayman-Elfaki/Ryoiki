using System.Linq.Expressions;
using Ryoiki;
using Shop.Catalog.Contracts;
using Shop.Orders.Contracts;

namespace Shop.Catalog.Domain;

[Specification]
public sealed partial record InCategory(Category Category)
{
    private Expression<Func<Product.Listed, bool>> Criteria() => product => product.Category == Category;
}

[Specification]
public sealed partial record CostsAtMost(Money Price)
{
    private Expression<Func<Product.Listed, bool>> Criteria() => product => product.Price <= Price;
}

[Specification]
public sealed partial record LowOnStock(int Below)
{
    private Expression<Func<Product.Listed, bool>> Criteria() => product => product.Stock < Below;
}

[Specification]
public sealed partial record SoldOutBefore(DateTimeOffset Moment)
{
    private Expression<Func<Product.SoldOut, bool>> Criteria() => product => product.SoldOutAt < Moment;
}

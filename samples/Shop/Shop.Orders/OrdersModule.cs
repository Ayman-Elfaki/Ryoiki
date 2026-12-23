using Microsoft.EntityFrameworkCore;
using Ryoiki;
using Ryoiki.EntityFrameworkCore;
using Shop.Orders.Domain;

namespace Shop.Orders;

[Module("orders")]
public static partial class OrdersModule;

public sealed partial class OrdersDb(DbContextOptions<OrdersDb> options) : ModuleDbContext(options)
{
    /// <summary>For <c>ListOrders</c>, which every customer opens all the time.</summary>
    protected override void OnRowsConfigured(ModelBuilder builder) =>
        builder.Entity<OrderRow>().HasIndex(row => row.Customer);
}

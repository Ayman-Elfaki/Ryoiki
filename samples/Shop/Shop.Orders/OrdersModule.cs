using Microsoft.EntityFrameworkCore;
using Ryoiki;
using Ryoiki.EntityFrameworkCore;
using Shop.Orders.Domain;

namespace Shop.Orders;

/// <summary>Whoever is not signed in has no business here. Every endpoint of the module asks this first.</summary>
[Module("orders"), Require<SignedIn>]
public static partial class OrdersModule;

public sealed partial class OrdersDb(DbContextOptions<OrdersDb> options) : ModuleDbContext(options)
{
    /// <summary>For <c>ListOrders</c>, which every customer opens all the time.</summary>
    protected override void OnRowsConfigured(ModelBuilder builder) =>
        builder.Entity<OrderRow>().HasIndex(row => row.Customer);
}

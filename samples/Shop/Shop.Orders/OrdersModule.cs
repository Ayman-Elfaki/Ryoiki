using Microsoft.EntityFrameworkCore;
using Ryoiki;
using Ryoiki.EntityFrameworkCore;

namespace Shop.Orders;

[Module("orders")]
public static partial class OrdersModule;

public sealed partial class OrdersDb(DbContextOptions<OrdersDb> options) : ModuleDbContext(options);

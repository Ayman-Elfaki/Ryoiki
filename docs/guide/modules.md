---
title: Modules and the host
---

# Modules and the host

A module is a part of your application that could almost be one of its own. It has its own domain, its own features and its own tables. All of them run in one process, which is
called a *modular monolith*: the clear borders of services, without a network between them.

## A module

<div class="code-label">You write</div>

[!code-csharp[](~/generated/orders-module.cs)]

One project is one module. `"orders"` is also the name of its schema in the database.

You do not register anything. The generator has seen every feature, handler, job and aggregate of the project, and writes the registration:

<div class="code-label generated">Ryoiki generates (shortened)</div>

```csharp
public static void ConfigureServices(IServiceCollection services)
{
    ModuleRegistration.AddModuleDatabase<OrdersDb>(services, "orders", "bulk", "mail");
    services.AddScoped<IAggregateStore<Order, OrderId>, AggregateStore<OrdersDb, Order, OrderId, OrderRow, OrderRowMapper>>();
    services.AddScoped<IOrderLookup>(static provider => provider.GetRequiredService<OrderLookup>());
    services.AddSingleton(new JobDefinition("orders", "expire-drafts", "0 3 * * *", null, ExpireDrafts.Run));
    services.AddScoped<PlaceOrder.Handler>();
    // … one line for everything in the module
    OnConfigureServices(services);
}

public static void MapEndpoints(IEndpointRouteBuilder endpoints)
{
    PlaceOrder.MapEndpoint(endpoints);
    // …
    OnMapEndpoints(endpoints);
}
```

The whole file is in [Every generated file](../internals/generated-files.md#module). `OnConfigureServices` and `OnMapEndpoints` are partial methods, for what you want to add yourself. A class of
your own becomes a service with `[Service]`.

## Contracts

If the orders module could use the tables of the billing module, there would be no border. So a module may not reference another one (`RYK007`). It may reference its **contracts**, a small project of their own:

```mermaid
flowchart TD
    Host["Shop.Host"] --> Orders & Catalog & Billing
    subgraph Modules
        Orders["Shop.Orders"]
        Catalog["Shop.Catalog"]
        Billing["Shop.Billing"]
    end
    subgraph Contracts
        OC["Shop.Orders.Contracts"]
        CC["Shop.Catalog.Contracts"]
        BC["Shop.Billing.Contracts"]
    end
    Orders --> OC & CC & BC
    Catalog --> CC & OC
    Billing --> BC & OC
    CC --> OC
    BC --> OC
```

A contracts project has three kinds of things:

- **Events** that others may react to, such as `OrderPlaced`
- **IDs and values** that these contain, such as `OrderId` and `Money`
- **Interfaces** for direct questions

This is such a question, in the contracts:

[!code-csharp[](~/generated/order-lookup-contract.cs)]

And the answer, in the module:

[!code-csharp[](~/generated/order-lookup.cs)]

It is `internal`. The billing module asks for an `IOrderLookup`, and does not know who answers.

## Asking or telling

There are two ways from one module to another:

| | Question (interface) | Event |
|---|---|---|
| When | Right now, while the caller waits | A moment later |
| For | Something that you need to know | Something that happened |
| Example | "Does this order exist?" | "An order was placed" |
| Can it change something over there? | No, only read | Yes, the other module decides itself |

**Nothing is saved in two modules in one commit.** That is on purpose. It is what keeps them apart, and what would let you make a service of one some day. If two things really have to change
together at every moment, they belong to the same module.

## The host

One project puts the modules together. This is all it takes:

```csharp
[assembly: RyoikiHost]

builder.Services.AddRyoiki(ryoiki => ryoiki.UseDatabase((options, schema) => options.UseNpgsql(connection)));
// …
app.MapRyoiki();
```

`AddRyoiki` and `MapRyoiki` are generated as well, from the modules that the project references:

<div class="code-label generated">Ryoiki generates</div>

[!code-csharp[](~/generated/host.cs)]

Add a reference to a module, and it is part of the application. While it does that, the generator also checks that no two modules have the same name, event or endpoint (`RYK009`).

## Remember

- One project, one module, one schema.
- Modules know only the contracts of each other.
- Registration is generated.

Next: [Events](events.md).

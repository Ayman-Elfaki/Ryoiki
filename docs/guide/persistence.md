---
title: Persistence
---

# Persistence

The domain knows nothing about a database. There are no virtual properties, no parameterless constructors and no private setters for the sake of EF Core. The
generator writes a second class for each aggregate that is made for the table, and the way from one to the other.

```mermaid
flowchart TB
    subgraph Domain["Yours: immutable, one type for each state"]
        D["Order.Draft<br/>Order.Placed<br/>Order.Cancelled"]
    end
    subgraph Generated["Generated: mutable, one class for each table"]
        R["OrderRow"]
        L["OrderLinesRow"]
    end
    subgraph PG["PostgreSQL, schema orders"]
        T[("orders")]
        TL[("order_lines")]
    end
    D -->|Apply| R
    R -->|ToDomain| D
    R --- L
    R <-->|EF Core| T
    L <-->|EF Core| TL
```

## The database class

<div class="code-label">You write</div>

[!code-csharp[](~/generated/orders-db.cs)]

That is an EF Core `DbContext`. Each module has one. You do not list the tables, because the generator knows the aggregates of the project. `OnRowsConfigured` is for
what it cannot know, such as an index.

If there is more to say, write a class for each row instead, as in any project with EF Core. This one is from the [restaurant](../../samples/Restaurant/README.md):

<div class="code-label">You write</div>

[!code-csharp[](~/generated/waitlist-configuration.cs)]

Nobody has to register it. The generator finds it and applies it after its own mapping.

## The rows

<div class="code-label generated">Ryoiki generates, for <code>Order</code></div>

[!code-csharp[](~/generated/order-row.cs)]

One table holds all the states. `State` has the name of the current one, and what not every state has may be null:

| Column | Draft | Placed | Cancelled |
|---|---|---|---|
| `id`, `customer` | ✓ | ✓ | ✓ |
| `ship_to_street`, `ship_to_city` | ✓ | ✓ | |
| `opened_at` | ✓ | | |
| `placed_at` | | ✓ | |
| `reason` | | | ✓ |
| `version` | ✓ | ✓ | ✓ |

This is the class with a status from [the page before](aggregates.md#a-class-with-a-status). It is fine here, because nobody but generated code can write to it (`RYK006`).

The entities have a table of their own. `Position` keeps their order.

## From the row to the domain

<div class="code-label generated">Ryoiki generates</div>

[!code-csharp[](~/generated/order-to-domain.cs)]

`Require` throws a `CorruptStateException` if a placed order has no `PlacedAt`. That can only happen if someone has changed the row by hand. It is better
to stop there than to go on with an order that cannot exist.

## From the domain to the row

<div class="code-label generated">Ryoiki generates</div>

[!code-csharp[](~/generated/order-apply.cs)]

It writes to the very row that was loaded. EF Core compares, and updates only the columns that have changed.

Look at the lines with `null`: when an order is placed, its `OpenedAt` is gone, because `Placed` has no such parameter. If you still need a value later, make it part of the next state.

## The mapping

<details><summary>The generated EF Core configuration</summary>

[!code-csharp[](~/generated/order-configure.cs)]

</details>

You see here what the types become: an ID is a `uuid`, a `Sku` is a text with at most 32 characters, and an `Address`
has `[Columns]`, so it gets two of its own. Without that attribute a record is one JSON column. `Version` is the concurrency token, which
[Consistency](consistency.md) is about.

Migrations work as in any project with EF Core, with the `dotnet ef` tool and one set for each module. In the sample they live in the host:

```powershell
dotnet ef migrations add Initial --project Shop.Host --context OrdersDb --output-dir Migrations/Orders
```

## Reading

To show data you do not need an aggregate. `Reads` has the rows as an `IQueryable`, and nothing that you read there can be saved:

<div class="code-label">You write</div>

[!code-csharp[](~/generated/get-order.cs)]

This is a plain query of EF Core. It selects the columns that the page needs, and nothing else.

- **To decide**, load an aggregate. It has all of its data and its rules.
- **To show**, query `Reads`. It takes only what you ask for.

## Remember

- You write states, the generator writes tables. Neither knows about the other.
- One table for each aggregate, and one for each list of entities.
- Only generated code writes. You read with `Reads`.

Next: [Specifications and loading](loading.md). Column types, pages, filters for tenants and more are in [Concepts](../concepts.md#persistence).

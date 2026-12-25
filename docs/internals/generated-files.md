---
title: Every generated file
---

# Every generated file

This page has one example of each file that Ryoiki generates. They come from [the sample shop](../../samples/Shop/README.md), and are written anew whenever this documentation is built.

> [!NOTE]
> Generated code has full names such as `global::Ryoiki.Error`, so that nothing in your project can get in its way. They are shortened here, unless it says **original**.

## ID

For `[Id] public readonly partial record struct OrderId;`

<details><summary><code>Shop.Orders.Contracts.OrderId.Id.g.cs</code></summary>

[!code-csharp[](~/generated/order-id.cs)]

</details>

- Reading the `Value` of an empty ID throws, so a mistake is noticed where it happens.
- `New` makes a version 7 GUID, which begins with the time.

[Guide: IDs and values](../guide/values.md)

## Value

For `Money`, a `[Value<decimal>(Min = 0)]` with a `Check`:

<details><summary><code>Shop.Orders.Contracts.Money.Value.g.cs</code></summary>

[!code-csharp[](~/generated/g-value.cs)]

</details>

- `Parse` returns a `Result`, and the constructor is private.
- `Rehydrate` is for reading from the database. Your code cannot call it (`RYK001`).

## Event

For `[Event("orders.order-placed", Version = 2, Key = nameof(OrderId))]`:

[!code-csharp[](~/generated/order-placed-generated.cs)]

`"OrderId"` is part of the key, so that an order and a customer with the same number are never mixed up.

[Guide: Events](../guide/events.md)

## Entity

[!code-csharp[](~/generated/g-entity.cs)]

## Specification

[!code-csharp[](~/generated/draft-owned-by-generated.cs)]

[Guide: Specifications and loading](../guide/loading.md)

## Aggregate

[!code-csharp[](~/generated/order-aggregate.cs)]

[Guide: Aggregates](../guide/aggregates.md)

## Rows

The table classes, the EF Core configuration, and the way from a state to a row and back. It also has a translation from the properties of a state to those of the row, which is what turns a
specification into SQL.

<details><summary><code>Shop.Orders.Domain.Order.Rows.g.cs</code>, original</summary>

[!code-csharp[](~/generated/order-rows-full.cs)]

</details>

[Guide: Persistence](../guide/persistence.md)

## Database

The other part of `OrdersDb`:

[!code-csharp[](~/generated/g-database.cs)]

`Retentions` comes from `KeepEnded` of the workflow.

## Handler of a feature

<details><summary><code>Shop.Orders.Features.PlaceOrder.Handler.g.cs</code>, original</summary>

[!code-csharp[](~/generated/place-order-full.cs)]

</details>

[Guide: Features](../guide/features.md)

## Handler of an event

[!code-csharp[](~/generated/cancel-unpaid-generated.cs)]

There is no commit here. `Inbox.Once` does it, together with the proof that the event was handled.

## Handler of a job

The methods to queue it:

[!code-csharp[](~/generated/remind-of-draft-generated.cs)]

And the one that a worker calls:

[!code-csharp[](~/generated/remind-of-draft-run.cs)]

[Guide: Jobs](../guide/jobs.md)

## Workflow

A workflow has the files of an aggregate, and one more with a method for each event and each timeout:

<details><summary><code>Shop.Orders.Fulfilment.Workflow.g.cs</code>, original</summary>

[!code-csharp[](~/generated/fulfilment-full.cs)]

</details>

[Guide: Workflows](../guide/workflows.md)

## Module

<details><summary><code>Shop.Orders.OrdersModule.Module.g.cs</code></summary>

[!code-csharp[](~/generated/orders-module-generated.cs)]

</details>

[Guide: Modules](../guide/modules.md)

## Host

[!code-csharp[](~/generated/host.cs)]

`AuditingContribution` is a plugin of the sample, which is neither a module nor known to them. [Extending](../extending.md#plugins-and-other-generators) shows how to write one.

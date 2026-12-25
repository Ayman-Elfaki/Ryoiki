---
title: The big picture
---

# The big picture

This page introduces the words that the rest of the documentation uses, and shows how the parts fit together. The examples come from
[the sample shop](../../samples/Shop/README.md), as they do in the guide.

## The words

| Word | Means | In code |
|---|---|---|
| **Value** | Text or a number that follows rules, such as a price | `[Value<decimal>]` |
| **Entity** | A part of something larger that has an identity, such as a line of an order | `[Entity]` |
| **Aggregate** | A thing that is loaded, decided about and saved as a whole, such as an order | `[Aggregate]` |
| **State** | Where an aggregate is in its life, such as *draft* or *placed*. Each is a type | A record in the aggregate |
| **Decision** | What an aggregate answers when it is asked to change: a new state and events, or an error | `Decision<Order.Placed>` |
| **Event** | Something that has happened, such as *an order was placed* | `[Event]` |
| **Feature** | Something that a user can do | `[Feature]` |
| **Policy** | Who may do it | `[Require<TPolicy>]` |
| **Job** | Work that runs later, or again and again | `[Job]` |
| **Workflow** | A process that waits for events and for time to pass | `[Workflow]` |
| **Module** | A part of the application with its own database schema | `[Module]` |
| **Host** | The application that contains the modules | `[assembly: RyoikiHost]` |

## From a request to its consequences

A customer places an order. This is everything that happens, and who takes care of it:

```mermaid
sequenceDiagram
    autonumber
    actor C as Customer
    participant F as PlaceOrder<br/>(feature)
    participant O as Order.Draft<br/>(aggregate)
    participant DB as PostgreSQL
    participant W as Worker<br/>with handlers

    C->>F: POST /orders/{id}/place
    F->>DB: load the draft
    F->>O: Place(now)
    O-->>F: Decision: Placed + OrderPlaced
    F->>DB: one commit: new state and event
    F-->>C: 200 OK
    Note over DB,W: a moment later
    W->>DB: take the event
    W->>DB: reservations, receipt, payment workflow
```

You write what is in `Order.Draft` and in the handlers. Everything between them is generated or comes with Ryoiki.

Two things are worth remembering from this picture:

1. **The new state and the event are saved in one commit.** Either both are there or neither, so an event cannot get lost.
2. **The customer does not wait for the consequences.** They follow a moment later, and are tried again if they fail.

## Modules

An application is made of modules. Each has its own schema, and knows the others only by their *contracts*: IDs, values, events and questions.

```mermaid
flowchart TB
    Host["Shop.Host<br/>the application"]
    subgraph modules["Modules"]
        Orders["Shop.Orders"]
        Catalog["Shop.Catalog"]
        Billing["Shop.Billing"]
    end
    subgraph contracts["Contracts"]
        OC["Shop.Orders.Contracts"]
        CC["Shop.Catalog.Contracts"]
        BC["Shop.Billing.Contracts"]
    end
    Host --> Orders & Catalog & Billing
    Orders --> OC & CC & BC
    Catalog --> CC & OC
    Billing --> BC & OC
    CC --> OC
    BC --> OC
```

An arrow means *references*. There is none from one module to another, and adding one does not compile. [Modules and the host](../guide/modules.md) says more.

## The packages

```mermaid
flowchart BT
    Core["<b>Ryoiki</b><br/>attributes, core types,<br/>generators and analyzers"]
    EF["<b>Ryoiki.EntityFrameworkCore</b><br/>storage, events, jobs, workflows"]
    Web["<b>Ryoiki.AspNetCore</b><br/>endpoints, OpenAPI"]
    Test["<b>Ryoiki.Testing</b><br/>assertions, work by hand"]
    EF --> Core
    Web --> Core
    Test --> EF
```

| Package | Reference it from |
|---|---|
| `Ryoiki` | Contracts |
| `Ryoiki.EntityFrameworkCore` | Modules |
| `Ryoiki.AspNetCore` | Modules with endpoints, and the host |
| `Ryoiki.Testing` | Tests |

## When things happen

It helps to know which part of Ryoiki works at which time:

| When | What | Example |
|---|---|---|
| While you type | Analyzers look for mistakes | `RYK014`: this decision is ignored |
| When you compile | Generators write the plumbing | `PlaceOrder.Handler` |
| When the host starts | Generated code registers the services and maps the endpoints | `AddRyoiki`, `MapRyoiki` |
| When a request comes | Generated code runs your feature | Load, `Handle`, commit |
| All the time | Workers deliver events and run jobs | The outbox |

Nothing is discovered with reflection when the host starts. What is wired up is decided when you compile, so most mistakes in it are compile errors.

Next: [Results and decisions](../guide/decisions.md).

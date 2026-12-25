---
title: Features
---

# Features

A feature is one thing that your application can do: place an order, show an order, list all orders. It is one class, in one place, with everything that belongs to it.

<div class="code-label">You write</div>

[!code-csharp[](~/generated/place-order.cs)]

| Part | What it says |
|---|---|
| `[Feature(Verb.Post, "/orders/{id}/place")]` | The endpoint. Leave out the verb and the route for a feature that only code calls |
| `Require<OwnsOrder>` | Who may do it |
| `Audited` | A behavior of the sample, which writes an audit log |
| `Command` | What the caller sends. `Id` comes from the route |
| `Handle` | The decision |
| `Respond` | What the caller gets. Without it, the answer is 204 |

There is no interface to implement and no base class. `Handle` takes what it needs, in any order: the message, loaded aggregates, services and a `CancellationToken`.

## What happens in a request

```mermaid
sequenceDiagram
    autonumber
    participant C as Caller
    participant E as Endpoint
    participant H as Generated handler
    participant F as Your PlaceOrder
    participant DB as Database
    C->>E: POST /orders/{id}/place
    E->>E: read the request into a Command
    Note over E: 400 with every problem, if there are any
    E->>H: Handle(command)
    H->>H: policies about the user: SignedIn
    Note over H: 403
    H->>DB: load the order
    Note over H: 404 or 409
    H->>H: policies about the order: OwnsOrder
    Note over H: 403
    H->>F: Handle(command, draft, …)
    F-->>H: Decision of Placed
    Note over H: the error of your rule, such as 422
    H->>DB: commit everything at once
    Note over H: 409 if someone was faster
    H->>F: Respond(placed)
    H-->>C: 200 with the response
```

All of this is in the generated file, and you can read it from top to bottom:

<div class="code-label generated">Ryoiki generates</div>

[!code-csharp[](~/generated/place-order-execute.cs)]

There is no reflection and no mediator that looks for a handler at runtime. If you wonder why a request was refused, set a breakpoint here.

## The endpoint

<div class="code-label generated">Ryoiki generates</div>

[!code-csharp[](~/generated/place-order-endpoint.cs)]

`ReadRequest` reads each property with the type that it has. If something is wrong it goes on and collects the rest, so the caller gets all problems at once. The endpoint also describes itself
for OpenAPI.

## Who may call it

A feature with a route has to say who may call it. If it does not, it does not compile (`RYK012`). Forgetting it is not possible:

- **`[Public]`**: anyone.
- **`[Require<TPolicy>]`**: whoever the policy allows. Several must all agree.
- On the module, `[Require<…>]` counts for all of its features. The orders module has `Require<SignedIn>`.
- On a `[FeatureGroup]` it counts for the features that name it as their `Group`. In the catalog that is everything only staff may do.

A policy is a class. It can be about the user alone, about the message, or about what was loaded:

[!code-csharp[](~/generated/owns-order.cs)]

`IPolicy<object, Order.Draft>` means: for any message, about a draft. Ryoiki asks it after loading the draft and before calling `Handle`.

## Reading and writing

A feature with the verb `Get`, or whose message is called `Query`, only reads. It cannot return a `Decision` or queue a job (`RYK010`), and it never commits.

What `Handle` returns decides what happens:

| It returns | Then |
|---|---|
| `Decision<T>` | The state and its events are saved |
| A tuple of decisions | All of them are saved, or none |
| `AllOrNothing<T>` | The same, for any number of them |
| `IEnumerable<Decision<T>>` | Each is saved on its own |
| `Result<T>` or a value | It is the response |
| Nothing | It is done |

Any of them can be a `Task`. Several aggregates in one feature look like this:

[!code-csharp[](~/generated/merge-orders.cs)]

`Validate` is for a rule about the request itself. It runs before anything is loaded.

## Keeping the response

The list of products is read all the time and hardly ever changes. `[Cached("00:10:00", typeof(Product))]` on `BrowseProducts` keeps each response in memory until a
product changes, whoever changes it, or ten minutes are over. If a cached feature reads an aggregate that it does not name, it does not compile (`RYK010`). Other hosts can lag behind a little.
[Concepts](../concepts.md#cached-responses) says how much, and what should not be cached.

## Around the feature

`Execute` is the inner part. Around it are your behaviors and the telemetry:

<div class="code-label generated">Ryoiki generates</div>

[!code-csharp[](~/generated/place-order-handle.cs)]

`Audited` is an attribute of the sample that wraps a feature in an `AuditBehavior`. [Extending](../extending.md) shows how to write one.

## Calling it from code

Every feature has a `Handler` that you can inject: `PlaceOrder.Handler`. It does the same as the endpoint, including the policies. A test or a background service can use it. Another
feature that commits cannot (`RYK010`), because one would commit in the middle of the other.

## Remember

- One class for one use case, with its endpoint, its message, its rules and its response.
- `Handle` only decides. Reading, checking, loading, saving and answering are generated.
- Who may call it is not optional.

Next: [Consistency](consistency.md). Files, forms, streams, ETags and more are in [Concepts](../concepts.md#features).

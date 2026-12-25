---
title: Documentation
description: Describe your domain and your use cases with attributes on plain C# types. Source generators write the plumbing.
---

# Ryoiki

Describe your domain and your use cases with attributes on plain C# types. Source generators write the plumbing, and code that would
put the system into an illegal state does not compile.

Ryoiki (領域, *domain*) is for modular monoliths on .NET, ASP.NET Core and EF Core.

## The problem

Take one sentence from a shop: *a customer places a draft order that has at least one line*. In a usual application that sentence is
spread over an endpoint, a request type, a validator, an authorization check, a repository, an entity with a status column, an EF Core
mapping, an exception handler and a message publisher. Most of it is plumbing, and each piece is a place for a mistake:

- Someone calls `order.Place()` on an order that is already placed, and nobody finds out until it runs.
- Someone saves the order and the process dies before the event is published.
- Two people change the same order, and the second one overwrites the first.
- Someone adds an endpoint and forgets to protect it.

## The idea

You write the sentence down once. This is the rule, a method of a draft order:

[!code-csharp[](~/generated/order-place.cs)]

And this is the whole use case, with its endpoint. It also cancels a reminder, in the same commit:

[!code-csharp[](~/generated/place-order.cs)]

A draft and a placed order are **two different types**. Only a draft has a `Place` method, so placing an order twice does not compile. The method returns a
`Decision`: the new state together with the event that explains it, or an error.

From these types, Ryoiki generates everything between the HTTP request and the database:

```mermaid
flowchart LR
    subgraph you["You write"]
        direction TB
        D["Domain<br/>[Aggregate] [Value] [Id]"]
        F["Use cases<br/>[Feature] [On] [Job]"]
    end
    subgraph gen["Ryoiki generates, when you compile"]
        direction TB
        E["Endpoint and request parsing"]
        P["Policies, loading, commit"]
        R["EF Core rows and mapping"]
        O["Outbox, inbox and jobs"]
        W["Registration in the host"]
    end
    you --> gen
    gen --> A["Your application"]
```

There is no reflection over your handlers and no container magic to guess at. The generated code is ordinary C# that you can read, and step through with a debugger. This
documentation shows it on every page.

## What you get

| Mistake | What prevents it |
|---|---|
| An action in the wrong state | Each state is a type with only its own methods |
| A placed order without lines | `NonEmpty` has no empty value |
| A forgotten state or error | A `switch` that misses one is a compile error |
| A lost event | It travels inside the `Decision` and is saved with the new state |
| A decision that rests on old data | What it loaded is checked again when it is saved |
| An unprotected endpoint | It does not compile without `[Require<TPolicy>]` or `[Public]` |

[See the real compiler errors](internals/illegal-code.md).

## Where to go

- **New here?** [Getting started](start/getting-started.md) goes from an empty folder to a running application.
- **Want the map first?** [The big picture](start/big-picture.md) shows how the parts fit together.
- **Learning it properly?** The [guide](guide/decisions.md) explains one idea on each page, with the code that you write and the code that is
  generated from it.
- **Curious how it works?** [How the generator works](internals/generator.md) and [every generated file](internals/generated-files.md).
- **Looking something up?** [Concepts](concepts.md) has every rule and edge case, and [diagnostics](diagnostics.md) every error.

> [!NOTE]
> Ryoiki needs .NET 11 and C# 15, and is tested on PostgreSQL. The packages are not on nuget.org yet, so
> [you build them yourself](start/getting-started.md#2-build-the-packages).

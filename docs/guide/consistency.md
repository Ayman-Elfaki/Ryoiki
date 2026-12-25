---
title: Consistency
---

# Consistency

Two employees open the same order. One cancels it, the other changes the address. Both press "Save" at the same moment. What happens?

## The version

Each row has a `Version`, which goes up with every change. When Ryoiki loads an aggregate it remembers the version, and it saves only if that has not changed:

```mermaid
sequenceDiagram
    participant A as Alice
    participant DB as Database
    participant B as Bob
    A->>DB: load order 1
    DB-->>A: version 5
    B->>DB: load order 1
    DB-->>B: version 5
    A->>DB: UPDATE … SET version = 6 WHERE id = 1 AND version = 5
    DB-->>A: 1 row
    Note over A: saved
    B->>DB: UPDATE … SET version = 6 WHERE id = 1 AND version = 5
    DB-->>B: 0 rows
    Note over B: Conflict, 409
```

Bob gets a `Conflict`, and nothing of that change is saved. Now it is time to look at the order again, and to decide again. This is called *optimistic concurrency*: nobody waits for a lock while thinking, because collisions are rare.

You do not have to do anything for it.

## Also what was only read

Something more subtle: a decision often rests on something that it does not change. Suppose that a feature loads a customer, sees that the account is active, and places an order. At the same moment
the account is closed. The order itself has no conflict, but the reason for it is gone.

That is why **everything that came through `[Load]` is checked at the commit**, whether it was changed or not. It is this line in the generated code:

```csharp
if (store.Guard(loaded_order!).TryGetValue(out Error? stale_order))
{
    return stale_order;
}
```

If anything that you have loaded has changed since, nothing is saved.

## One commit

A decision about several aggregates of a module is saved together. Return a tuple:

[!code-csharp[](~/generated/merge-orders.cs)]

If one of them is rejected, none is saved. One order never gets the lines while the other one keeps them too.

The [events](events.md) of a decision, and the [jobs](jobs.md) that the handler queues, are rows in the same database. They are in the same commit as well:

```mermaid
flowchart LR
    subgraph TX["One transaction"]
        O["orders<br/>state = Placed"]
        E["outbox<br/>OrderPlaced"]
        J["jobs<br/>reminder cancelled"]
    end
    TX -->|commit| OK["All of it"]
    TX -->|fails| NO["Nothing"]
```

## What one aggregate cannot know

"No other product has this SKU" is not something that a product can check. Two could be created at the same moment. The database can, with a unique index. Ryoiki makes a `Conflict` of
it, and you can give it a name:

[!code-csharp[](~/generated/catalog-db.cs)]

## Trying again

If the answer to a conflict is always "the same again", let the feature do it:

```csharp
[Feature(Verb.Put, "/products/{id}/price", RetryOnConflict = 3), Require<Staff>]
```

It loads again and calls `Handle` again, up to three more times. Do that only if `Handle` does nothing outside of the database.

## Which tool for which rule

| The rule | Use |
|---|---|
| Is about one thing | An [aggregate](aggregates.md) |
| Is about a few things of one module, and must hold at every moment | A tuple of decisions |
| Is about all of them, such as "unique" | An index or a constraint |
| May become true a little later | An [event](events.md) |
| Is about several modules | An event, or a [workflow](workflows.md) |

## Remember

- What you loaded has not changed when your decision is saved, or it is not saved.
- State, events and jobs are one commit.
- What you read through `Reads` is **not** checked. Load what a decision rests on.

Next: [Modules](modules.md). All the rules are in [Concepts](../concepts.md#consistency).

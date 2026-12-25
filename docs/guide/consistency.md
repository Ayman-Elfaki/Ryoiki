---
title: Consistency
---

# Consistency

Two requests about the same order arrive at the same moment. One cancels it, the other changes the address. What happens?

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

Bob gets a `Conflict`, and nothing of that change is saved. Now it is time to look at the order again, and to decide again. This is called *optimistic concurrency*: no request keeps others out while it decides, because collisions are rare.

You do not have to do anything for it. But it only covers what happens between loading and saving, which is a part of a single request.

## What someone saw on the screen

People are slower than requests. Alice opens a form, goes for a coffee, and presses "Save" ten minutes later. In between, Bob has changed the same product. Alice's request loads the
version of Bob, changes it, and saves. Nothing has changed *during the request*, so there is no conflict, and Bob's change is overwritten.

Ryoiki cannot know what was on the screen, unless you tell it. Send the version along with the data of the form, and let the client send it back:

<div class="code-label">You write</div>

[!code-csharp[](~/generated/change-price.cs)]

`[Load(Version = …)]` compares it with the version that was loaded. If it is another one, the answer is a `Conflict`. Do that for every form that shows data and changes it.
[Concepts](../concepts.md#the-version-that-a-caller-has-seen) has the details, and the same with [ETags](../concepts.md#etags).

## Also what was only read

Something more subtle: a decision often rests on something that it does not change. Suppose that a feature loads a customer, sees that the account is active, and places an order. At the same moment
the account is closed. The order itself has no conflict, but the reason for it is gone.

That is why **everything that came through `[Load]` is checked at the commit**, whether it was changed or not. It is this part of the generated code:

[!code-csharp[](~/generated/place-order-guard.cs)]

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

- A form needs `[Load(Version = …)]`, because the version is otherwise only compared within one request.
- What you loaded has not changed when your decision is saved, or it is not saved.
- State, events and jobs are one commit.
- What you read through `Reads` is **not** checked. Load what a decision rests on.

Next: [Modules](modules.md). All the rules are in [Concepts](../concepts.md#consistency).

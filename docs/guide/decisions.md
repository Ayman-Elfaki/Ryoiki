---
title: Results and decisions
---

# Results and decisions

Most code has two ways to say that something went wrong: it returns null, or it throws. Both are easy to overlook, because the compiler says nothing if
you do. Ryoiki uses a third way: **what can fail returns either a value or an error**, and the compiler makes sure that you look at both.

## Result: a value or an error

`Result<T>` holds either a `T` or an `Error`. A `switch` over it has to handle both:

```csharp
var text = Money.Parse(input) switch
{
    Money price => $"That is {price}.",
    Error error => error.Message,
};
```

Leave out the second line and the project does not compile (`CS8509`). There is nothing to unwrap first, because `Result<T>` is a union type of C# 15.

Values and errors convert to it by themselves, so a method just returns one or the other:

```csharp
static Result<Money> Discount(Money price, decimal percent) => percent is < 0 or > 100
    ? new DomainError("discount.invalid", "A discount is between 0 and 100 percent.")
    : Money.Parse(decimal.Round(price.Value * (100 - percent) / 100, 2));
```

## Error: why something did not happen

There is a fixed set of errors, plus one that is open for your own:

[!code-csharp[](~/generated/error.cs)]

An error is something that is *expected* to happen now and then, such as an order without lines. An endpoint turns each kind into the right answer:

| Error | HTTP status | Use it for |
|---|---|---|
| `Validation` | 400 | Input that is malformed |
| `Forbidden` | 403 | Someone who may not do this |
| `NotFound` | 404 | Something that is not there |
| `Conflict` | 409 | Something that is not possible in this state, or that someone else has changed |
| `DomainError` | 422 | A rule of your business that says no. Give it a code of its own |
| `Unexpected` | 500 | Everything else. The details are only in the log |

What nobody expects, such as a database that is down, is still an exception.

## Decision: a new state, with its events

A `Result` says what came out. When an aggregate changes, that is not enough: others may need to know *what happened*. That is why aggregates return a `Decision<T>`:

```mermaid
flowchart LR
    Q["order.Place(now)"] --> D{"Decision&lt;Placed&gt;"}
    D -->|Accepted| A["State: Placed<br/>Events: OrderPlaced"]
    D -->|Rejected| R["Error: order.empty"]
```

[!code-csharp[](~/generated/order-place.cs)]

Read it like a sentence: *if there are lines, the order is placed, and that raises `OrderPlaced`. Otherwise it is an error.* `Raise` puts the event into the decision. It does not send anything.

That is the important part. The event cannot get lost on the way, because it is not on a way: it is **in** the value that you return. Whoever saves the new state has the events in the same hand.

### Chaining decisions

`Then` goes on with the next step if the first one was accepted, and keeps the events of both:

```csharp
draft.Add(line).Then(next => next.Place(now))
```

If the first step is rejected, the second does not run, and the error is the result.

### Nothing is saved yet

A decision is only a value. Nothing has changed in the database, or anywhere else, until a handler returns it. That makes the domain easy to test, and it also means that a decision that you
drop does nothing. So that is an error as well:

```csharp
order.Place(now);          // RYK014: the decision is ignored
return order.Place(now);   // fine
```

## How it is made

`Decision<T>` is a small type without any magic:

<details><summary>The source code of <code>Decision&lt;T&gt;</code></summary>

[!code-csharp[](~/generated/decision.cs)]

</details>

A bare state converts to a decision, but only inside its own aggregate. Anywhere else that is `RYK001`, because the events that belong to the change would be missing.

## Remember

- `Result<T>` is a value or an error. `Decision<T>` is a new state with its events, or an error.
- Expected failures are values, never exceptions.
- A decision does nothing until a handler returns it.

Next: [IDs and values](values.md). All the rules are in [Concepts](../concepts.md#results-and-decisions).

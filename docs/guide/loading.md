---
title: Specifications and loading
---

# Specifications and loading

Nearly every action begins in the same way: find something, answer with an error if it is not there, and with another one if it is in the wrong state. With `[Load]`
that is a parameter.

## By ID

```csharp
static Decision<Order.Placed> Handle(Command command, [Load] Order.Draft order, …)
```

The type of the parameter says it all. `order` is an `Order`, so its ID is the property of type `OrderId` in the command. It has to be a `Draft`:

```mermaid
flowchart TD
    A["[Load] Order.Draft order"] --> B{"Is there a row<br/>with this ID?"}
    B -->|no| N["404 NotFound"]
    B -->|yes| C{"Is its state Draft?"}
    C -->|no| X["409 Conflict"]
    C -->|yes| H["Handle(…, order)"]
```

<div class="code-label generated">Ryoiki generates, before it calls <code>Handle</code></div>

```csharp
var found_order = await store.Load<Order.Draft>(message.Id, cancellationToken);
if (found_order.TryGetValue(out Error? missing_order))
{
    return missing_order;
}
```

`Handle` never sees null, and never a wrong state. That is why there are no `if` statements at its beginning.

## By a rule

Sometimes the ID is not enough. A specification is a rule with a name:

<div class="code-label">You write</div>

[!code-csharp[](~/generated/draft-owned-by.cs)]

It is about `Order.Draft`, a type of your domain. It knows nothing of rows. Ryoiki can use it in two ways:

- **In the database**, as a `WHERE` clause. The rule about a draft is translated into one about its row, and `state = 'Draft'` is added.
- **In memory**, with `IsSatisfiedBy(order)`, for example in a test.

<div class="code-label generated">Ryoiki generates</div>

[!code-csharp[](~/generated/draft-owned-by-generated.cs)]

So you can put rules together: `new StaleDraft(before) & !new DraftOwnedBy(id, customer)`.

If you use something that SQL cannot express, that is an error when you compile (`RYK011`), and not when a customer clicks.

### Using it

[!code-csharp[](~/generated/add-product.cs)]

`[Load<DraftOwnedBy>]` needs to know *which* customer. The static method `Mine` returns the specification, and it can ask for services: here for the current user. Someone else's order is
a 404, as if it did not exist.

Without such a method Ryoiki fills the parameters of the specification from properties of the command with the same names. Be careful with that: it only knows what
the caller has sent, which is not proof of who is asking.

## Many at once

Load a list to do something with everything that fits:

[!code-csharp[](~/generated/stale-draft.cs)]

[!code-csharp[](~/generated/expire-drafts.cs)]

`Max` is not optional. Somewhere there is always a table that is larger than you thought.

## All the forms

| Parameter | Gets | If there is none |
|---|---|---|
| `[Load] Order.Draft order` | The one with the ID | 404, or 409 in another state |
| `[Load] Order.Draft? order` | The same | Null, or 409 in another state |
| `[Load] Order order` | The one with the ID, in any state | 404 |
| `[Load<Spec>] Order.Draft order` | The one that matches | 404 |
| `[Load<Spec>] Order.Draft? order` | The one that matches | Null |
| `[Load<Spec>(Max = 100)] IReadOnlyList<Order.Draft> orders` | All that match, up to `Max` | An empty list |

A nullable parameter is the way to "create it or change it".

## Remember

- `[Load]` finds, checks the state, and answers for you.
- A specification is a rule about the domain that also runs in the database.
- What was loaded is checked again when the decision is saved. That is the topic of [Consistency](consistency.md).

Next: [Features](features.md). All the rules are in [Concepts](../concepts.md#specifications-and-load).

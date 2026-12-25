---
title: Aggregates
---

# Aggregates

An aggregate is a thing that is always loaded, decided about and saved as a whole. In the shop, an order with its lines is one.

## A class with a status

This is how an order often looks:

```csharp
public class Order
{
    public Guid Id { get; set; }
    public OrderStatus Status { get; set; }        // Draft, Placed, Cancelled
    public List<OrderLine> Lines { get; set; }
    public DateTimeOffset? PlacedAt { get; set; }   // only if placed
    public string? CancelReason { get; set; }       // only if cancelled
}
```

The comments are the problem. What they say is true only if everyone who touches the class respects it. The type allows a placed order without a `PlacedAt`, or a draft with a `CancelReason`.

## A type for each state

In Ryoiki each state is a type, with exactly the data that it has and the actions that are possible:

<div class="code-label">You write</div>

[!code-csharp[](~/generated/order.cs)]

```mermaid
stateDiagram-v2
    [*] --> Draft: Open
    Draft --> Draft: Add, Remove, SendTo, Take, Reprice
    Draft --> Placed: Place / OrderPlaced
    Draft --> Cancelled: Merge, Expire
    Placed --> Cancelled: Cancel / OrderCancelled
    Placed --> Cancelled: Replace / OrderReplaced
```

What follows from it:

- `Placed` always has a `PlacedAt`. It is not nullable, so there is nothing to check.
- `Placed.Lines` is `NonEmpty`. A placed order without lines cannot exist.
- `Placed` has no `Add`. Nobody can add a line to an order that is on its way.
- `Cancelled` has no methods at all. Nothing leads out of it.

## The parts

The shape says what each part is. There are no more attributes to learn:

| You write | It is |
|---|---|
| A `closed partial record` with `[Aggregate]` | The aggregate. `closed` means that nobody else can derive from it, so the compiler knows every state |
| A `sealed partial record` in it that derives from it | A state |
| A `static` method that returns a `Decision` | A *factory*: the beginning of its life. Here `Open` |
| A method of a state that returns a `Decision` | A *transition*: from this state to that one |

Everything is immutable. `Add` does not change the draft, it returns another one. `with` works inside the aggregate, but not outside of it (`RYK001`), so nobody can get around the rules.

The compiler also checks that every state can be reached (`RYK005`). One that no factory or transition leads to is a mistake.

## Entities

A line of an order has an identity: you can change its price, and it is still the same line. But it does not exist without its order. That is an entity:

[!code-csharp[](~/generated/order-line.cs)]

| A list of | Holds |
|---|---|
| `EntityList<T>` | Any number of entities, each only once. `With` adds one, or replaces the one with the same ID |
| `NonEmpty<T>` | At least one. `NonEmpty.From(items)` returns null if there are none |

`NonEmpty.From(Lines) is { } lines` in `Place` is therefore both the check and the proof. After it, `lines` is a type that cannot be empty, and that is what `Placed` asks for.

## Looking at every state

`Order` is closed, so a `switch` over it is complete when it has every state. There is no `default` branch in which a new one could hide:

```csharp
var text = order switch
{
    Order.Draft => "Not placed yet",
    Order.Placed placed => $"Placed at {placed.PlacedAt}",
    Order.Cancelled cancelled => $"Cancelled: {cancelled.Reason}",
};
```

If you add a state `Shipped` next month, every such `switch` stops compiling until you have decided what it means there.

## What is generated

Not much, because the aggregate is already complete:

<div class="code-label generated">Ryoiki generates</div>

[!code-csharp[](~/generated/order-aggregate.cs)]

Two drafts are equal if they have the same ID, whatever else is in them. That is what identity means. A draft and a placed order are never equal, even if they are the same order. Ask `SameIdentityAs` for that.

The interesting part is how it is stored, which is [another page](persistence.md).

## How large should it be?

Everything in an aggregate is loaded and saved together, and of two people who change it at the same moment only one succeeds. So make it as small as its rules allow:

- Put things together if a rule about them must hold *at every moment*. "A placed order has at least one line" needs the lines in the order.
- Keep things apart if they may agree a moment later, and use an [event](events.md). The stock of a product is not in the order.
- Refer to another aggregate by its ID, never by the object.

## Remember

- Each state is a type. What is not possible has no method.
- Factories and transitions return decisions, and only the aggregate itself creates its states.
- A `switch` over an aggregate has to know every state.

Next: [Persistence](persistence.md). All the rules are in [Concepts](../concepts.md#aggregates).

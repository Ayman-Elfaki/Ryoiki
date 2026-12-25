---
title: Workflows
---

# Workflows

Some things take days. The shop waits for a payment, sends a reminder after two days, and gives up after three. Meanwhile the customer may change the order. A handler
cannot wait that long, so someone has to remember where things are.

In Ryoiki that is nothing new. It is an aggregate whose transitions are called by events and by time.

<div class="code-label">You write</div>

[!code-csharp[](~/generated/fulfilment.cs)]

```mermaid
stateDiagram-v2
    [*] --> AwaitingPayment: OrderPlaced
    AwaitingPayment --> Completed: PaymentReceived
    AwaitingPayment --> Superseded: OrderReplaced
    AwaitingPayment --> AwaitingPayment: after 2 days / PaymentDueSoon
    AwaitingPayment --> Abandoned: after 3 days / PaymentOverdue
    Completed --> RefundDue: OrderReplaced
    Superseded --> RefundDue: PaymentReceived
    RefundDue --> [*]
    Abandoned --> [*]
```

| You write | It means |
|---|---|
| `[On]` on a static method | The event starts a new workflow |
| `[On]` on a method of a state | The event moves it on, if it is in this state |
| `[On(After = "3.00:00:00")]` | Three days after it came into this state |
| `[On(At = nameof(RemindAt))]` | At the time in this property |

The code is the diagram. What happens if the payment comes after the order was replaced? Look at `Superseded`: there is a `Pay`, and it leads to `RefundDue`.

## When an event arrives

An event belongs to the workflow with the same ID, here the `OrderId`. Ryoiki loads it, and calls the method of its current state:

<div class="code-label generated">Ryoiki generates</div>

[!code-csharp[](~/generated/fulfilment-payment.cs)]

This is a `switch` over the state. If it is `AwaitingPayment` or `Superseded`, `Pay` is called. The other states know nothing of a payment, so that is `null`, and it is not an accident that nobody sees:

- **Too early**: a later state would handle it, or the workflow does not exist yet. The event is tried again. Events of two modules come in any order, so this is normal.
- **Too late**: no state that can still come handles it. The event ends as [dead work](failures.md), because someone should look at it. `IfLate = Otherwise.Ignore` says that nobody has to.

`IfMissing` is the same for a workflow that does not exist.

## When time passes

<div class="code-label generated">Ryoiki generates</div>

[!code-csharp[](~/generated/fulfilment-timeouts.cs)]

When a workflow enters `AwaitingPayment`, two [jobs](jobs.md) are queued in the same commit, one for each deadline. When one of them is due, it looks whether the workflow is still in that state:

<div class="code-label generated">Ryoiki generates</div>

[!code-csharp[](~/generated/fulfilment-giveup.cs)]

If the payment came in the meantime, nothing happens. You never have to cancel a deadline.

## It only changes itself

`GiveUp` does not cancel the order. The order is another aggregate, so the workflow raises an event, and a handler does the rest:

[!code-csharp[](~/generated/cancel-unpaid.cs)]

Here is the whole story of an order that nobody pays, through two modules:

```mermaid
sequenceDiagram
    autonumber
    participant O as Order
    participant F as Fulfilment
    participant P as Product (catalog)
    O->>F: OrderPlaced
    Note over F: waits for<br/>the payment
    O->>P: OrderPlaced
    Note over P: units reserved
    Note over F: 2 days:<br/>reminder
    Note over F: 3 days:<br/>gives up
    F->>O: PaymentOverdue
    Note over O: Cancelled
    O->>P: OrderCancelled
    Note over P: units released
```

This is what others call a *saga*: several steps that each commit on their own, and steps that undo them. There is no transaction over all of it, and no need for one.

## History and end

`History = true` keeps every step with its time and its cause, so that you can show them. `KeepEnded` deletes a workflow some time after it has ended, which is when it is in a state that nothing leads out of.

## Remember

- A workflow is an aggregate that is moved by events and time.
- Its states say which events make sense. Too early waits, too late is noticed.
- It affects others by raising events.

Next: [When something fails](failures.md). All the rules are in [Concepts](../concepts.md#workflows).

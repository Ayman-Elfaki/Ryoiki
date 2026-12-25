---
title: Events
---

# Events

An order was placed. The catalog has to reserve the products, the customer wants a receipt, and someone has to wait for the payment. None of this is the business of `PlaceOrder`. It says what
happened, and others react.

## Raising an event

<div class="code-label">You write, in the contracts of the module</div>

[!code-csharp[](~/generated/order-placed.cs)]

The name is what is stored, so you can rename the class later. `Version` and `Key` are explained below. The aggregate raises the event with its decision:

[!code-csharp[](~/generated/order-place.cs)]

## Handling an event

<div class="code-label">You write</div>

[!code-csharp[](~/generated/cancel-unpaid.cs)]

The event is the first parameter, and everything else works as in a [feature](features.md): `[Load]`, services, decisions. There can be any number of handlers for one event, in
any module that references the contracts. None of them knows about the others.

## Nothing gets lost: the outbox

What if the process stops right after saving the order, and before anyone has been told? If events were only in memory, they would be gone. So the event is **saved in the same transaction** as
the order, in a table that is called `outbox`. A worker reads it from there:

```mermaid
sequenceDiagram
    autonumber
    participant F as PlaceOrder
    participant O as Schema orders
    participant W as Worker of orders
    participant H as Handler in the catalog
    participant C as Schema catalog
    rect rgba(128,128,128,0.12)
        Note over F,O: One transaction
        F->>O: UPDATE orders: Placed
        F->>O: INSERT INTO outbox: OrderPlaced
    end
    W->>O: Is anything due?
    O-->>W: OrderPlaced
    W->>H: Handle(OrderPlaced)
    rect rgba(128,128,128,0.12)
        Note over H,C: One transaction
        H->>C: the changes of the handler
        H->>C: INSERT INTO inbox: seen
    end
    W->>O: OrderPlaced is done
```

The worker looks right after a commit, and once a second in any case. So it usually takes only a moment.

## Nothing happens twice: the inbox

Now suppose that the process stops between step 7 and step 8. The handler has done its work, but the worker could not write that down. After a restart it delivers the event again.

That is what the `inbox` is for. The handler saves "I have seen this event" **together with its changes**. If the event comes again, that row is there already, and the handler is not called:

<div class="code-label generated">Ryoiki generates</div>

[!code-csharp[](~/generated/cancel-unpaid-generated.cs)]

`Inbox.Once` is around everything. The rest is what you know from features.

> [!IMPORTANT]
> This protects what is in the database of the module. An email cannot be taken back, so a handler that sends one can send it twice. Put that into a [job](jobs.md) of its own, and make it as small as
> possible.

## In which order?

Usually in the order in which they were raised, but do not rely on it: one may be tried again while others go on, and several hosts share the work. If the order matters, say what the event is about:

```csharp
[Event("orders.order-placed", Key = nameof(OrderId))]
```

Then an event waits until all earlier ones about the same order are finished. Events about other orders do not wait. This has [limits](../concepts.md#order), because the order comes from the clocks of your hosts, and a long transaction may commit late.

## When it changes

Your code changes, but yesterday's events are still in the outbox. Something new that is nullable or has a default is no problem. For anything else, make a new `Version` and keep a handler for the old one until its events are gone. The sample does that:

[!code-csharp[](~/generated/schedule-receipt.cs)]

`ScheduleReceiptV1` next to it does the same for `OrderPlacedV1`.

## On every host

A handler runs on *one* of your hosts. For something that each of them keeps in memory, such as a cache, there is `[On(EveryHost = true)]`. The responses of features have one already: [`[Cached]`](features.md#keeping-the-response).

## Remember

- An event is saved with the change that it tells about.
- It is delivered at least once. Its effect in the database happens once.
- Whoever raises it does not know who listens.

Next: [Jobs](jobs.md). Secrets, context and more are in [Concepts](../concepts.md#events).

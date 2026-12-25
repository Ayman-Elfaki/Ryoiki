---
title: When something fails
---

# When something fails

There are two very different ways to fail, and Ryoiki keeps them apart:

- A **request** fails while someone waits. They get an answer and decide what to do.
- **Background work** fails while nobody looks. It has to help itself, and tell someone if it cannot.

## In a request

What you expect is an [`Error`](decisions.md#error-why-something-did-not-happen), and it becomes the right status. What you do not expect is an exception. It is a 500, the details are only in the log, and nothing
is saved.

## In the background

An event or job that fails is tried again, a bit later each time:

```mermaid
flowchart TB
    F["It failed"] --> R{"Is there a rule<br/>for this error?"}
    R -->|no, or Retry| A{"Was it the<br/>16th attempt?"}
    A -->|no| W["Wait: 2 s, 4 s, 8 s …<br/>up to 5 minutes"] --> T["Try again"]
    A -->|yes| D["Dead"]
    R -->|GiveUp| D
    R -->|Skip| S["Done, with the reason"]
    R -->|Pause| P["The whole queue waits"] --> T
    D --> G["GaveUp: tell the others"]
```

That is right for a network that is down for a minute. It is pointless for a product that is no longer sold, and then you can say so:

<div class="code-label">You write</div>

[!code-csharp[](~/generated/reserve-stock.cs)]

`[OnError("product.discontinued", Reaction.GiveUp)]` is about the code of an error. `[OnError<HttpRequestException>(Reaction.Pause, For = "00:05:00")]` is about an exception.

| Reaction | Use it when |
|---|---|
| `Retry` | It may work next time. This is what happens without a rule |
| `GiveUp` | It will never work |
| `Skip` | It does not matter |
| `Pause` | The other side is down, so the rest would fail too |

## Telling the others

`GaveUp` in the code above makes an event of the failure. The orders module hears that a product could not be reserved, and someone can talk to the customer. The event is saved together with the end of the job.

## Dead work

What was given up stays in its table, with its data and the reason, until someone deals with it. Usually you fix the cause first and then say "again":

```csharp
await catalog.DeadGroups(WorkType.Job, new());                                       // what failed, why and how often
await catalog.Retry(WorkType.Job, new DeadFilter { Kind = "product.out_of_stock" }); // all of these again
await catalog.Discard(WorkType.Job, new() { Until = lastMonth });                    // or delete them
```

`catalog` is an `IOperations`, and there is one for each module. The same is available over HTTP, for whoever you allow:

```csharp
app.MapRyoikiOperations<Staff>("/ops");
```

## An outage

If another system is down for an hour, everything that needs it would use up its attempts. A breaker stops a queue when too much in it fails, and starts it again after a while:

```csharp
workers.Breaker = new Breaker(FailureRatio: 0.5, Minimum: 10, Window: TimeSpan.FromMinutes(1), Pause: TimeSpan.FromMinutes(5));
```

## Remember

- Try again is the default. Say so if it is pointless.
- Nothing disappears. What was given up waits for you.
- `GaveUp` makes a failure something that your domain can react to.

Next: [Testing](testing.md). All the rules are in [Concepts](../concepts.md#when-something-fails), and [Dead work](../concepts.md#dead-work) has the HTTP requests.

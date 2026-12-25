---
title: Watching it run
---

# Watching it run

A click today may send an email in three days. If that goes wrong, you want to know which click it was.

## Traces

Ryoiki produces [OpenTelemetry](https://opentelemetry.io/) traces and metrics. Turn them on in the host:

```csharp
builder.Services.AddOpenTelemetry()
    .WithTracing(tracing => tracing.AddSource(Telemetry.Name))
    .WithMetrics(metrics => metrics.AddMeter(Telemetry.Name));
```

The ID of the trace is saved with every event and job. So everything that a request causes belongs to one trace, even if it runs days later on another machine:

```mermaid
flowchart TB
    subgraph T["One trace"]
        direction TB
        R["POST /orders/…/place"] --> E["OrderPlaced"]
        E --> H1["ReserveOrderedProducts"] --> J1["reserve-stock"]
        E --> H2["ScheduleReceipt"] --> J2["send-receipt"]
        E --> H3["Fulfilment"] -->|3 days later| J3["GiveUp"]
    end
```

`[Traced]` on a property of a message makes it a tag, so that you can search for an order by its ID:

```csharp
public sealed partial record Command([Traced] OrderId Id);
```

## Metrics

| Metric | Tells you |
|---|---|
| `ryoiki.feature.duration` | How long features take, and how they end |
| `ryoiki.work.duration` | The same for events and jobs |
| `ryoiki.queue.waiting` | How much is due and not done. If it grows, your workers are too slow |
| `ryoiki.queue.dead` | How much was given up. It should be 0 |

## Health

```csharp
builder.Services.AddHealthChecks().AddRyoiki();
```

This reports `Degraded` if there is dead work, if something is more than five minutes late, or if a queue is paused.

> [!WARNING]
> Use it to tell someone, and not to restart the host. A restart does not bring a dead event back.

## Who was it?

In the background nobody is signed in. `IWorkContext` knows who caused the work: `CausedBy<CustomerId>()` is the user of the first request, and `CorrelationId` is the same for all that followed from it. This is for logs. It does not give anyone any rights.

## See it yourself

[The sample shop](../../samples/Shop/README.md) runs with .NET Aspire, which shows the traces and metrics in a dashboard. Place an order there, and follow it.

That is the end of the guide. If you want to know how the generated code comes to be, go on with [How the generator works](../internals/generator.md). To look something up, go to the
[Concepts](../concepts.md).

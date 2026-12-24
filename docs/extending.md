# Extending

## Your own attributes in the pipeline

Mark an attribute with `[Behavior]` and every feature that carries it is wrapped:

```csharp
[Behavior(typeof(AuditBehavior<,>))]
public sealed class AuditedAttribute : Attribute;

public sealed class AuditBehavior<TMessage, TResponse>(AuditLog log) : IBehavior<TMessage, TResponse>
    where TResponse : notnull
{
    public async Task<Result<TResponse>> Handle(TMessage message, Next<TResponse> next, CancellationToken cancellationToken)
    {
        var result = await next();
        log.Add(new AuditEntry(message?.ToString() ?? "", result.Succeeded));
        return result;
    }
}
```

`next()` includes the commit, so its result is final. Around a [`[Streamed]`](concepts.md#more-than-200-and-204) feature it returns before the first
item is read. On a module class, the attribute applies to every feature in it.
Behaviors of the module run outside those of the feature. A constraint such as `where TMessage : IAudited` does not choose the
features: one that does not meet it is an error (RYK010). Put the attribute only on those that do.

### Around event handlers, jobs and workflows

What runs in the background has an interface of its own, because it answers nobody:

```csharp
[Behavior(typeof(AuditBehavior<,>)), Behavior(typeof(AuditWork<>))]
public sealed class AuditedAttribute : Attribute;

public sealed class AuditWork<TMessage>(AuditLog log) : IWorkBehavior<TMessage>
{
    public async Task<Delivery> Handle(TMessage message, WorkInfo work, NextWork next, CancellationToken cancellationToken)
    {
        var delivery = await next();
        log.Add(new AuditEntry($"{work.Name}, attempt {work.Attempt}", delivery is Delivery.Done));
        return delivery;
    }
}
```

An attribute can have one behavior of each kind, as here, or only one of them. On a module it covers whatever its behaviors are
for. On a feature, handler, job or workflow that none of them is for, it is an error (RYK010).

- The message is the event, the `Args` of a job, or a `Success` for a job without any. A [batch](concepts.md#batches) has its behaviors around it once,
  with an `IReadOnlyList<Args>` as the message. On a workflow they are around each event and each timeout, whose message is a `TimeoutArgs`.
- `next()` includes the commit, so a conflict there is its result. What the handler had changed or queued before it failed is
  forgotten. A behavior can save something of its own afterwards.
- Each attempt has them around it. A handler that is already done with an event, and a job that `UniqueFor` skips, do not.
- Without `next()` the work counts as whatever the behavior returns: `new Delivery.Done { Skipped = "why" }` ends it for good.
  Say `Skipped` for an event handler, because a plain `Done` leaves no proof: the handler comes again if another one still needs the event.
- An event that a workflow [ignores](concepts.md#events-that-do-not-fit) is a `Done` with a `Skipped` that says why.
- An exception after `next()` does not undo the commit. An event handler is not run again for that reason, but a job is.

`IWorkContext` holds what [goes along](concepts.md#what-goes-along) with the work. To set a value for every request, use a middleware or a behavior
on the module, and to use it in the background, a work behavior.

## Attributes of ASP.NET Core

Any other attribute on a feature, on its `Handle` method or on the module becomes metadata of the endpoint, as it would on an
endpoint written by hand:

```csharp
[Feature(Verb.Post, "/reservations"), Public, EnableRateLimiting("reservations"), RequestSizeLimit(10_000)]
public static partial class Reserve
{
    [EndpointSummary("Reserves a table")]
    static Decision<Reservation.Held> Handle(Command command, TimeProvider clock) => ...
}
```

One on the feature counts more than the same one on the module, and both count more than what Ryoiki says itself, such as the tag
with the module's name. The host needs the matching middleware, such as `UseRateLimiter()`.

`[ResponseCache]` writes its headers without any middleware, but not on errors. `[OutputCache]` keeps answers on the server, and
needs `UseOutputCache()`.

They only protect the endpoint. A feature called from code through its `Handler` never meets them, but it does meet its policies.
So `[Authorize]` comes on top of a `[Require<TPolicy>]` and does not replace it. Use it for a login challenge, with a 401, or an
authentication scheme. Next to `[Public]` it is an error (RYK012), because ASP.NET Core would let everyone in.

## Replaceable services

Register your own after `AddRyoiki(...)` to replace a default.

| Service | Default | Replace it to |
|---|---|---|
| `ICurrentUser` | The `sub` or name identifier claim of the request | Use another identity |
| `IErrorMapper` | Problem details, as listed in [Concepts](concepts.md) | Change responses |
| `IEventTransport` | Runs handlers in this process | Send events through a broker |
| `IJobScheduler`, keyed by module | The module's `jobs` table | Use another scheduler. What has a `Unique`, `UniqueFor` or `ExpiresAfter` relies on the table |
| `IAggregateStore<TAggregate, TId>` | EF Core rows | Store one aggregate differently |
| `TimeProvider` | The system clock | Test |

An `IWorkflowStore` that wraps the one for workflows has to pass on its `Trigger`, or the [history](concepts.md#history) of a workflow does not
say what led to a step.

`Guard` of an `IAggregateStore` must return a `Conflict` if the aggregate changed since that instance was loaded, also when
that happened in the same unit of work, for example because another feature was called.

An `IEventTransport` that runs handlers itself calls `EventSubscription.Handle`, which follows their rules for failures and
remembers who is done with an event. `Deliver` only runs the handler. `EventEnvelope` says which attempt it is and whether it is
the last one. If you make envelopes yourself, pass `Attempt` on: a handler that gave an event up takes a first attempt for
someone who wants it tried anew. Pass `Context` on as well, or the handlers do not know what
[goes along](concepts.md#what-goes-along) with the event. If `HasSecret` is set, the payload contains a [secret](concepts.md#secrets): pass that on
as well, and neither store nor log the payload. `GiveUp` is called when the attempts have run out without an answer, for example because the
process died. A transport that wraps another one has to pass both calls on.

`IUnitOfWork.Reset` forgets everything that was loaded or changed, so that a feature can start over. An implementation of your
own that keeps what it loaded needs it.

`ConfigureWorkers` inside `AddRyoiki(...)` tunes polling, leases, batches, retries, what to do about failures, and how long
finished work is kept.

## Module hooks

A module class can add what the generator does not know about:

```csharp
[Module("orders")]
public static partial class OrdersModule
{
    static partial void OnConfigureServices(IServiceCollection services) => services.AddHttpClient();

    static partial void OnMapEndpoints(IEndpointRouteBuilder endpoints) => endpoints.MapGet("/ping", () => "pong");
}
```

## Plugins and other generators

A plugin is any assembly that announces a public static class:

```csharp
[assembly: ModuleContribution(typeof(AuditingContribution))]

public static class AuditingContribution
{
    public static void ConfigureServices(IServiceCollection services) => services.AddSingleton<AuditLog>();
}
```

The host calls `ConfigureServices(IServiceCollection)` and `MapEndpoints(IEndpointRouteBuilder)` if they exist. Modules use
the same mechanism.

Your own source generator can read Ryoiki's public attributes and emit this marker too. Generators do not see each other's
output within one project, but the host sees every referenced assembly already compiled, so contributions always arrive.

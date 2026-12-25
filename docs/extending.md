# Extending

## Your own attributes in the pipeline

Mark an attribute with `[Behavior]`, and whatever carries it is wrapped: a feature, an event handler, a job or a workflow. On a module
class it applies to everything in the module.

```csharp
[Behavior(typeof(AuditBehavior<,>))]
public sealed class AuditedAttribute : Attribute;

public sealed class AuditBehavior<TMessage, TOutcome>(AuditLog log, IWorkContext context) : IBehavior<TMessage, TOutcome>
    where TOutcome : IOutcome
{
    public async Task<TOutcome> Handle(TMessage message, Next<TOutcome> next, CancellationToken cancellationToken)
    {
        var outcome = await next();
        log.Add(new AuditEntry(context.Work?.Name ?? typeof(TMessage).FullName!, outcome.Succeeded));
        return outcome;
    }
}
```

The outcome of a feature is a `Result<TResponse>`, and that of background work a `Delivery`. Both are an `IOutcome`, which only says
whether it succeeded. What the interface has as its outcome decides what the behavior is around:

| Write | Around |
|---|---|
| `class Audit<TMessage, TOutcome> : IBehavior<TMessage, TOutcome>` | Everything |
| `class Cache<TMessage, TResponse> : IBehavior<TMessage, Result<TResponse>>` | Features. It can answer without `next()` |
| `class Watch<TMessage> : IBehavior<TMessage, Delivery>` | Event handlers, jobs and workflows |

- On a module a behavior skips what it is not for. An attribute on a feature, handler, job or workflow that none of its behaviors is for
  is an error (RYK010).
- `next()` includes the commit, so its outcome is final. Around a feature with a [`Stream`](concepts.md#more-than-200-and-204) it returns before
  the first item is read.
- Behaviors of the module run outside those of the feature or handler.
- A constraint such as `where TMessage : IAudited` does not choose what is wrapped: a message that does not meet it is an error (RYK010). Put
  the attribute only on those that do.

### Around event handlers, jobs and workflows

`IWorkContext.Work` has the name of the handler or job and the number of the attempt. It is null in a feature that a request has called.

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
on the module.

## Attributes of ASP.NET Core

Any other attribute on a feature, on its `Handle` method, on its [group](concepts.md#features) or on the module becomes metadata of the endpoint, as it would on an
endpoint written by hand:

```csharp
[Feature(Verb.Post, "/reservations"), Public, EnableRateLimiting("reservations"), RequestSizeLimit(10_000)]
public static partial class Reserve
{
    [EndpointSummary("Reserves a table")]
    static Decision<Reservation.Held> Handle(Command command, TimeProvider clock) => ...
}
```

One on the feature counts more than the same one on its group, that one more than one on the module, and all of them more than what Ryoiki says itself, such as the tag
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

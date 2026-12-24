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

`next()` includes the commit, so its result is final. On a module class, the attribute applies to every feature in it.
Behaviors of the module run outside those of the feature. A constraint such as `where TMessage : IAudited` does not choose the
features: one that does not meet it is an error (RYK010). Put the attribute only on those that do.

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
| `IJobScheduler`, keyed by module | The module's `jobs` table | Use another scheduler |
| `IAggregateStore<TAggregate, TId>` | EF Core rows | Store one aggregate differently |
| `TimeProvider` | The system clock | Test |

`Guard` of an `IAggregateStore` must return a `Conflict` if the aggregate changed since that instance was loaded, also when
that happened in the same unit of work, for example because another feature was called.

`ConfigureWorkers` inside `AddRyoiki(...)` tunes polling, leases, batches, retries and how long finished work is kept.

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

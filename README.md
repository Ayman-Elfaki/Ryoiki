# Ryoiki

Describe your domain and your use cases with attributes on plain C# types. Source generators write the plumbing, and
code that would put the system into an illegal state does not compile.

```csharp
[Aggregate]
public closed partial record Order(OrderId Id)
{
    public static Decision<Draft> Open(OrderId id, CustomerId customer) => new Draft(id, customer, []);

    public sealed partial record Draft(OrderId Id, CustomerId Customer, EntityList<OrderLine> Lines) : Order(Id)
    {
        public Decision<Placed> Place(DateTimeOffset at) => NonEmpty.From(Lines) is { } lines
            ? new Placed(Id, Customer, lines, at).Raise(new OrderPlaced(Id, at))
            : new DomainError("order.empty", "An order needs at least one line.");
    }

    public sealed partial record Placed(
        OrderId Id, CustomerId Customer, NonEmpty<OrderLine> Lines, DateTimeOffset PlacedAt) : Order(Id);
}

[Feature(Verb.Post, "/orders/{id}/place"), Require<OwnsOrder>]
public static partial class PlaceOrder
{
    public sealed partial record Command(OrderId Id);

    static Decision<Order.Placed> Handle(Command command, [Load] Order.Draft order, TimeProvider clock) =>
        order.Place(clock.GetUtcNow());
}
```

That is the whole feature. Ryoiki generates the endpoint, request parsing with all errors at once, authorization, loading,
an EF Core update of only the changed columns, optimistic concurrency, and the outbox entry for `OrderPlaced`.

- Placing an order twice does not compile: `Placed` has no `Place` method.
- A placed order without lines cannot exist: `NonEmpty` has no empty value.
- An event cannot be lost: it travels inside the `Decision` and is saved with the new state.
- A decision cannot rest on old data: if anything it loaded has changed by the time it is saved, it is a conflict.
- Two aggregates that must change together do: a handler returns both decisions, and both are saved or neither.
- Forgetting a state or an error in a `switch` is a compile error.

## Requirements

.NET 11 and C# 15. Tested on PostgreSQL. No provider-specific SQL is used, but other databases are untested.

## Getting started

The packages are not published. Build them into `artifacts/packages` and use that folder as a NuGet source:

```powershell
pwsh eng/test-packages.ps1
```

| Package | Reference it from | Contains |
|---|---|---|
| `Ryoiki` | contracts projects | Attributes, core types, generators and analyzers |
| `Ryoiki.EntityFrameworkCore` | modules | Persistence, outbox, jobs, workflows |
| `Ryoiki.AspNetCore` | modules with endpoints, the host | HTTP endpoints and OpenAPI |
| `Ryoiki.Testing` | test projects | Assertions, and events and jobs that run by hand |

A module is one assembly with its own database schema:

```csharp
[Module("orders")]
public static partial class OrdersModule;

public sealed partial class OrdersDb(DbContextOptions<OrdersDb> options) : ModuleDbContext(options);
```

The host references the modules and wires them all up:

```csharp
[assembly: RyoikiHost]

builder.Services.AddRyoiki(ryoiki => ryoiki.UseDatabase((options, schema) => options.UseNpgsql(connection)));
app.MapRyoiki();
```

[tests/PackageConsumer](tests/PackageConsumer/Program.cs) is a complete application in one file.

## The attributes

| Attribute | Goes on | Meaning |
|---|---|---|
| `[Id]`, `[Value<T>]` | partial record | Typed identity; validated value |
| `[Entity]`, `[Aggregate]` | record | Child with identity; consistency boundary |
| `[Event(name)]` | record | Something that happened, with a stable wire name |
| `[Specification]` | record | A named rule that works in SQL and in memory |
| `[Module(name)]` | static class | One assembly, one schema |
| `[Feature]`, `[Feature(Verb.Get, "/route")]` | static class | A use case, with or without an endpoint. Its options are `RetryOnConflict`, `Idempotent`, `ValidateOnly`, `Form` and `Stream` |
| `[Load]`, `[Load<TSpecification>]` | parameter | Load by ID or by rule. The commit fails if it changed in the meantime |
| `[Require<TPolicy>]`, `[Public]` | feature | Who may call it. An endpoint needs one of them |
| `[Service]` | class | Pure domain service, or a service in the container |
| `[On]` | class or workflow method | React to an event, or to time passing. A class can do so on every host |
| `[Job(name)]` | static class | Scheduled or queued work |
| `[Secret]` | property of an event or `Args` | Gone from the database when the work is over |
| `[Workflow]` | record | A persisted process driven by events |
| `[Behavior]`, `[ModuleContribution]`, `[RyoikiHost]` | attribute, assembly | Extension and host wiring |

Everything else follows from the shape of the code: a record nested in an aggregate is a state, a static method
returning a `Decision` is a factory, and an instance one is a transition.

## Read on

The [documentation](https://ayman-elfaki.github.io/Ryoiki/) explains Ryoiki from the beginning, with diagrams and the code that it generates.
Start with [Getting started](https://ayman-elfaki.github.io/Ryoiki/start/getting-started.html). To look something up:

- [Concepts](docs/concepts.md): how each part behaves and why.
- [Diagnostics](docs/diagnostics.md): what each RYK error means and how to fix it.
- [Extending](docs/extending.md): behaviors, replaceable services and your own generators.
- [Testing](docs/testing.md): events, jobs and time in tests.
- [Ryoiki and Wolverine](docs/wolverine.md): the terms side by side, what is tested where, and what is missing.
- [Gaps](docs/gaps.md): what a real application needs that Ryoiki does not offer yet.
- [samples/Shop](samples/Shop/README.md): a shop that uses nearly every feature, with a web interface to watch them work.
- [samples/Restaurant](samples/Restaurant/README.md): reservations, where the same table must never be promised twice and much depends on time.
- [samples/Notes](samples/Notes/Program.cs): the small application from Getting started.

## Working on this repository

The integration tests start PostgreSQL in Docker.

```powershell
dotnet test --solution Ryoiki.slnx
```

So do the samples. The READMEs of the [shop](samples/Shop/README.md) and the [restaurant](samples/Restaurant/README.md) say what to try and where
each feature is.

```powershell
dotnet run --project samples/Shop/Shop.AppHost
```

```powershell
dotnet run --project samples/Restaurant/Restaurant.AppHost
```

When you change what a generator emits, set `UPDATE_SNAPSHOTS=1` for one run of `Ryoiki.Generators.Tests` and review the
changed files in its `Snapshots` folder.

## License

[MIT](LICENSE). Changes are listed in the [changelog](CHANGELOG.md).

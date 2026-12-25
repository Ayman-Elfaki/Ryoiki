# Concepts

## Results and decisions

`Result<T>` is either a `T` or an `Error`. `Error` is a closed set (`Validation`, `NotFound`, `Conflict`, `Forbidden`,
`Unexpected`) plus `DomainError`, which carries your own code and message.

`Decision<T>` is what aggregates return: a new state with the events it raised, or an error. `Then` chains transitions and
keeps all their events:

```csharp
draft.Add(line).Then(next => next.Place(now))
```

## IDs and values

An `[Id]` is a struct around a version 7 GUID. `OrderId.New()` creates one. Reading the value of a `default` ID throws, and
analyzers, JSON and endpoints all refuse empty ones.

A `[Value<T>]` can only be obtained from `Parse`, which returns a `Result`. Two hooks refine it:

```csharp
[Value<string>(MaxLength = 32, Pattern = "^[A-Z0-9-]+$")]
public sealed partial record Sku
{
    static partial void Normalize(ref string value) => value = value.ToUpperInvariant();
}
```

`Min` and `Max` are exact for whole numbers and decimals of up to 15 digits. An attribute can only hold them as a `double`, so
use `Check` for longer ones. `MinLength` and `MaxLength` count as `string.Length` does, where most emoji are two.

`Check(T value, ref string? problem)` adds a rule. Stored values are read without validation, so making a rule stricter
never locks you out of existing rows.

The OpenAPI document describes a value as its primitive, with its lengths, bounds and pattern. They are left out if the
value has a `Normalize` method, because it accepts input that breaks them, and so is a pattern that JavaScript cannot read.

## Aggregates

Each lifecycle state is its own type with exactly the data and transitions it has. All of them are immutable, and only the
aggregate can create them.

Equality compares identity within one state type. A `Draft` and a `Placed` with the same ID are not equal; use
`SameIdentityAs` for that, and `ShouldHaveSameContentAs` from `Ryoiki.Testing` to compare content in tests.

Most aggregates end in a state, which remembers them. One that should leave nothing behind can decide to be removed:

```csharp
public Decision<Removed<Listed>> Remove() =>
    Reservations.Count > 0 ? CatalogErrors.Reserved : this.AsRemoved().Raise(new ProductRemoved(Id));
```

A handler returns that like any other decision, also in a tuple, a list or `AllOrNothing`. The row and its children are deleted if
the aggregate is still as it was loaded, together with the events in one commit. An entity that another aggregate takes over in
the same commit moves there. `Respond` gets the `Removed<Listed>`, whose `State` is what the aggregate was last. A workflow cannot
be removed (RYK005), because the next event for it would start another one.

## Persistence

The generator writes a mutable row class per aggregate, internal to the module, and the mapping in both directions. Saving
copies the new state onto the row that was loaded, so EF Core updates only columns that changed.

- `State` holds the name of the current state. Renaming a state type needs a data migration.
- A row holds the parameters of a state or entity. Any other property that could be set does not compile (RYK008), because it
  would be lost. One that is computed from the parameters is fine.
- Columns a state does not have are set to null when the aggregate enters it. Data you still need must be part of the new state.
- `Version` changes on every save, also when only a child changed. The loser of a race gets a `Conflict`.
- Entities live in child tables. Other immutable records are stored as JSON, unless they have [`[Columns]`](#records-in-columns).
  Events and job arguments are JSON too. It must be able to restore them exactly, so abstract types, `object` and tuples do not
  compile (RYK008).
- An entity can move to another list of the same kind, within its aggregate or to another aggregate in the same commit. It has
  one parent at a time: if it also stays where it was, the commit throws. Give a copy an ID of its own.
- JSON that lacks a value is not restored with nulls. What you add to such a record later must be nullable or have a default,
  because older data does not have it. An event can also get a new version instead. Enums are stored by name.
- Times are kept as exactly as the database can. PostgreSQL has microseconds, a tenth of what .NET has, so a time that was just
  decided can differ in the last digit from the one that is loaded later.
- A response cannot hold `NaN` or infinity, because JSON has no way to write them. It would be a 500, so make such a number nullable.
- Requests are as strict. That includes the items of collections at any depth, also in dictionaries. Nulls are not found
  directly in a list that is itself the property of a state, in a generic record where the items are of a type parameter, and in
  a collection type that does not say whether its items may be null, such as a class deriving from `List<string>`.
- Instants are stored in UTC, also inside a `[Value]`. Prefer `DateTimeOffset`. A `DateTime` that does not say what it is counts
  as UTC. For the time on a clock, choose a [column type](#configuring-rows), such as `timestamp`. Then nothing is converted.
- An aggregate with several lists of entities is loaded with several queries, in a short transaction of its own (repeatable
  read), so that all of them see the same moment.
- `OrdersDb.Reads` exposes the rows, untracked, for queries. Enum columns hold names there too, so SQL compares and sorts them
  alphabetically, not in the order of the members.
- A query can look into a value or an ID: `row.Name.Value.ToLower().Contains(text)`, `EF.Functions.ILike(row.Name.Value, "%tea%")`,
  `row.Lines.Sum(line => line.Quantity.Value * line.Price.Value)`. That works on the columns of a row, not inside a JSON column. Give a
  record that you search in [columns of its own](#records-in-columns). To compare whole values, leave it out: `row.Sku == sku`.
- `[Aggregate(Stamped = true)]` adds `CreatedAt` and `UpdatedAt` to the row, for lists and support. Decisions do not see them. A time
  that a rule depends on, such as when an order was placed, belongs in the state. If you add it to an aggregate that has rows already,
  the migration would give them a time in the year 1. Write `defaultValueSql: "now()"` into it instead, or something better you know.
- `ToPage` reads long lists in [pages](#pages).
- Override `OnRowsConfigured` in your database class to add indexes, choose column names and the like, or write a
  [configuration class](#configuring-rows) for each row.

### Records in columns

```csharp
[Columns]
public sealed record Address(string Street, string City);
```

A state or entity that has an `Address? ShipTo` stores it in the columns `ship_to_street` and `ship_to_city` instead of in one with JSON. Then queries,
[pages](#pages), indexes and [specifications](#specifications-and-load) can look into it:

```csharp
reads.Orders.Where(row => row.ShipTo!.City == city).OrderBy(row => row.ShipTo!.City)     // null has no city, so nothing is thrown
builder.Entity<OrderRow>().HasIndex(row => row.ShipTo!.City);
order => order.ShipTo != null && order.ShipTo.City == City                              // in a specification
```

- It can hold IDs, values, enums and simple types, but no lists and no other records. One of its parameters must be required, because otherwise an
  empty record would look like a missing one (RYK008).
- Only the columns that changed are written, as for the state itself. A new record with the same content writes nothing.
- The specification is also evaluated in memory, so it has to check for null first. The query in SQL need not.
- In a list, an event or the arguments of a job the attribute changes nothing. There such a record is JSON like any other.
- `[Columns]` on a record that has rows already changes the schema. Look at the migration before you run it. EF Core does not copy the data, and it
  can even take a new column for a new name of the old one, which leaves the JSON in it. Add the new columns, copy with SQL, and only then drop the old
  one. The Shop does that in its migration `AddressColumns`.

### Configuring rows

The usual `IEntityTypeConfiguration` of EF Core works for the rows, and you need not register it:

```csharp
internal sealed class CouponConfiguration : IEntityTypeConfiguration<CouponRow>
{
    public void Configure(EntityTypeBuilder<CouponRow> coupon) => coupon.HasIndex(row => row.Code).IsUnique();
}
```

- The generated mapping comes first, then these classes in the order of their names, then `OnRowsConfigured`. The last one wins.
- They are internal, like the rows, and have a constructor without parameters. Generated code creates them, so anything else does not compile
  (RYK010). One class configures one row. An abstract base class can say what several have in common.
- What needs the database class itself, such as a [filter by tenant](#rows-that-not-everyone-may-see), belongs in `OnRowsConfigured`. So does
  what is not about a single row, such as a sequence.
- A configuration of an entity of your own is not applied, because it may be for another `DbContext`. Do that in `OnRowsConfigured`, with
  `builder.ApplyConfiguration(new …())`.

### Pages

```csharp
[Feature(Verb.Get, "/orders")]
public static partial class ListOrders
{
    public sealed partial record Query(Cursor? Cursor, int Size = 20);

    public sealed record Item(OrderId Id, string State, DateTimeOffset? PlacedAt);

    static Task<Result<Page<Item>>> Handle(Query query, OrdersDb.Reads reads, CancellationToken cancellationToken) =>
        reads.Orders.OrderByDescending(row => row.PlacedAt).ToPage(
            query.Cursor, query.Size, row => new Item(row.Id, row.State, row.PlacedAt), cancellationToken: cancellationToken);
}
```

A `Page` has the `Items` and two cursors, `Next` and `Previous`, which are null at the end and the start of the list. The client sends one back
to get there. A cursor holds what the item there is sorted by. The query goes on after that instead of counting rows, so the last page
is as fast as the first if there is an index, and nothing is repeated or left out because something was added in between.

- The order is that of the query, by any number of columns and in both directions. The ID is added, so that it is always the same.
- What has no value comes last in both directions, such as an order that was not placed yet.
- `Size` is brought into the range from 1 to `maxSize`, which is 100 unless you say otherwise. `withTotal: true` also counts the list.
- A cursor from another list, or from another order of it, is a `Validation` error about `cursor`. It does not remember the filters, so
  the client has to send them again.
- Anyone can read a cursor. Do not sort by what a caller must not know.
- Sort by columns or something calculated from them. An index helps if it has the same columns, and the ID last.

### Rows that not everyone may see

A query filter keeps the rows of other branches, tenants or customers out of `Reads`, of `[Load]` and of everything decided from
it. Ask for the scope in the constructor of the database class:

```csharp
public sealed partial class SalesDb(DbContextOptions<SalesDb> options, BranchScope scope) : ModuleDbContext(options)
{
    private BranchId? Branch => scope.Branch;

    protected override void OnRowsConfigured(ModelBuilder builder) =>
        builder.Entity<OrderRow>().HasQueryFilter(row => Branch == null || row.Branch == Branch);
}
```

`BranchScope` is a scoped service of your own that the host fills, for example in a middleware. Events and jobs run without a
user, so here they see every branch. Make sure that a request never does: refuse the ones without a branch.

- Someone else's aggregate is a 404, like one that does not exist. Creating one with its ID is a `Conflict`.
- The filter does not say which branch a new aggregate belongs to. Pass it to the factory.
- It must be a property of the database class, as above. EF Core builds the model once, and would keep the first value of anything else.

### What needs nothing special

| You need | On Ryoiki |
|---|---|
| Soft delete | A state that nothing leads out of, such as `Discontinued`. Specifications about other states do not find it |
| Numbers for documents | `builder.HasSequence<long>("invoice_numbers")`, and a `[Service]` that reads `nextval`. A decision that is not saved leaves a gap |
| Something after the commit | A [behavior](extending.md): its `next()` includes the commit. Only features have them. If it must not get lost, raise an event |
| A request or response that fits none of [these](#more-than-json) | An endpoint of your own in `OnMapEndpoints`, which calls the feature's `Handler`. Protect it yourself, RYK012 does not see it |
| A lock around "find or create" | A `[Load]` that may be null, and a unique index. Of two callers at the same moment one gets a `Conflict` |
| A lock around "at most ten" | A counter in an aggregate that each of these decisions changes. The second one gets a `Conflict` |

## Specifications and `[Load]`

A specification is written once, about a domain state. It becomes a SQL `WHERE` clause when loading and a compiled check in
`IsSatisfiedBy`. Combine them with `&`, `|` and `!`.

| Parameter | Loads | If there is none |
|---|---|---|
| `[Load] Order.Draft order` | By the ID in the message. If it has several of that type, name one: `[Load(Key = "From")]` | 404, or 409 if it is in another state. Which one is only logged |
| `[Load<DraftOwnedBy>] Order.Draft order` | The one match | 404 |
| `[Load] Order.Draft? draft` | The same, but there may be none | Null, or 409 if it is in another state |
| `[Load<DraftOwnedBy>] Order.Draft? draft` | The one match, or none. Several are a failure | Null, also if there is one in another state |
| `[Load<StaleDraft>(Max = 100)] IReadOnlyList<Order.Draft> drafts` | Up to `Max`, ordered by ID | An empty list |

A specification's parameters are filled from message properties of the same name and type. If the feature has a static
method that returns the specification, that is used instead, and it can ask for services.

A parameter that may be null is how to create something or change it, whichever is needed. If two callers create it at the same
moment, a unique index or the ID decides, and one of them gets a `Conflict`. A policy about its state does not compile (RYK010),
because there may be nothing to ask about.

### The version that a caller has seen

The commit notices changes since the aggregate was loaded, but not since a user opened a form. For that, let the client send
back the `row.Version` that it was shown:

```csharp
public sealed partial record Command(ProductId Id, Money Price, long? Version);

static Decision<Product.Listed> Handle(Command command, [Load(Version = nameof(Command.Version))] Product.Listed product) =>
    product.ChangePrice(command.Price);
```

If it is another one by now, the answer is a `Conflict`, after the policies and before `Handle`. Make the property a `long` if every
caller has to send it. What null means depends on whether there has to be an aggregate:

| Sent | `[Load] X x` | `[Load] X? x`, and there is one | `[Load] X? x`, and there is none |
|---|---|---|---|
| A version | Compared | Compared | `Conflict`, it is gone |
| Null | Not checked | `Conflict`, the caller has not seen it | `Handle` can create it |

> A specification filled from the message only knows what the caller sent. To check **who** is asking, write the method and
> use `ICurrentUser`, or add a policy.

## Features

`Handle` takes the message, loaded aggregates, services and a `CancellationToken`, in any order. It returns a `Decision`,
`AllOrNothing` or a list of them, a tuple of these, a `Result`, a plain value, or nothing. Any of them may be a `Task`.

1. The request is read into the message, collecting every problem into one 400 response. What it leaves out gets the default
   of its parameter, if there is one.
2. `Validate(message)`, if present, returns more `Violation`s for rules across fields.
3. Policies about the user or the message run, then a `Validate` that takes more than the message, then
   aggregates load, then policies about a loaded state run.
4. `Handle` runs. A returned decision is saved: updated if that very aggregate was loaded, otherwise added. So a feature can
   load one order and create another.
5. Everything commits once.
6. `Respond(state)`, if present, creates the response. After a tuple it takes every new state, in the same order. Without
   one the endpoint answers 204.

`Validate` may take services and a `CancellationToken`, and return a `Task` or an `IAsyncEnumerable<Violation>`:

```csharp
static async IAsyncEnumerable<Violation> Validate(
    Command command, ICatalogLookup catalog, [EnumeratorCancellation] CancellationToken cancellationToken)
{
    foreach (var sku in command.Skus)
    {
        if (await catalog.Find(sku, cancellationToken) is null)
        {
            yield return new Violation("skus", $"{sku} does not exist.");
        }
    }
}
```

Such a `Validate` runs after the policies about the user and the message, so that it tells strangers nothing. Nothing is locked
or loaded yet, and what it saw can change until the commit. So it is there to explain, and a rule that has to hold belongs in the
aggregate or in a [constraint](#constraints-of-the-database).

A value means the same in the route, the query string and the body, and there is one way to write it:

| Type | Written as |
|---|---|
| Numbers | `1234.5`, without separators for thousands. `NaN` and infinity are refused, because JSON cannot hold them |
| `DateTimeOffset` | `2027-01-31T12:00:00Z` or `2027-01-31T12:00:00+01:00`. Without an offset it would depend on the server's time zone. In a query string `+` stands for a space, so write `%2B` there |
| `DateOnly`, `TimeOnly`, `TimeSpan` | `2027-01-31`, `12:30`, `1.00:00:00` for a day. `30` alone would be 30 days and is refused |
| Enums | One name, in any case. Several only in a body, and only for `[Flags]` |

The message of a feature with a route can only be set through its parameters (RYK010).

A feature with a route says who may call it: one or more `[Require<TPolicy>]`, which must all agree, or `[Public]`. `[Public]` also
counts for ASP.NET Core: such an endpoint stays open under a fallback policy or `RequireAuthorization()` of the host. A
policy about a state is asked about every aggregate loaded in that state. Leaving out both does not compile (RYK012).
`SignedIn` is the one policy that comes with Ryoiki.

A `[Require<TPolicy>]` on the module is asked first by every endpoint in it, except the `[Public]` ones. It can only be a policy
about the user. Features without a route do not ask it, because code calls them, often where nobody is signed in.

If only some of the endpoints of a module have something in common, such as those for staff, put them into a group:

```csharp
[FeatureGroup("/portal"), Require<Staff>, EndpointGroupName("portal")]
public static class Portal;

[Feature(Verb.Get, "/rooms", Group = typeof(Portal))]
public static partial class ListRooms
```

- The endpoint is at `/portal/rooms`. The prefix can be left out, and cannot have a placeholder.
- The policies of the group are asked after those of the module and before those of the feature. As on a module they can only be about the user,
  and a `[Public]` feature asks none of them. If the group has one, its features need no `[Require<TPolicy>]` of their own.
- Attributes of ASP.NET Core on the group are [on every endpoint](extending.md#attributes-of-aspnet-core) in it. With `[EndpointGroupName("portal")]`
  they are in an OpenAPI document of their own, `AddOpenApi("portal", options => options.AddRyoiki())`, and no longer in the others.
- A [`Location`](#more-than-200-and-204) that starts with `/` is one in the same group. Return a complete address for one in another group.
- Several modules can use the same group. Put it into an assembly that they share, together with its policies.
- A [behavior](extending.md) cannot be on a group, and a group cannot be in another one.

A policy that does not care which message it is about says so, and serves every feature:

```csharp
public sealed class OwnsOrder : IPolicy<object, Order.Draft>, IPolicy<object, Order.Placed>
```

It can name an interface of the messages instead of `object`. The state has to be the exact one that a feature loads. If a
feature loads another state of that aggregate, it does not compile (RYK010), because the policy would not be asked.

A feature whose message is called `Query`, or whose verb is `Get`, only reads. It never commits, so it cannot return a
`Decision` or queue a job.

Every feature also gets an injectable `Handler` class, to call it from code with the same pipeline: from your own endpoint, a
hosted service or a test. A feature, event handler or job that commits cannot take the `Handler` of another feature that
does (RYK010), because the inner one would commit in the middle of the outer one. Return a tuple of decisions, or raise an event.

| Error | Status |
|---|---|
| `Validation` | 400 |
| `Forbidden` | 403 |
| `NotFound` | 404 |
| `Conflict` | 409, or 412 if [`If-Match`](#etags) asked for another version |
| `DomainError` | 422 |
| `Unexpected` | 500, with details only in the log |

An anonymous caller also gets 403, not 401. Add ASP.NET Core's own authorization in front if you need a login challenge, for
example with `[Authorize]` next to the policy. Its other attributes [work as well](extending.md#attributes-of-aspnet-core).

`ICurrentUser` knows the ID and the claims of the caller. `Claims("role")` returns every value of one.

A feature or job may return a list of decisions. Each is saved on its own, and one that is rejected or conflicts is logged
and skipped, not retried. So is one that the database refuses, for example because it breaks a constraint of your own. Any other
failure, such as an outage, ends the run, and a job is tried again. That suits recurring jobs, whose next run finds what is left.
An event handler cannot do that, because its decisions must commit together with the proof that it ran. It can return `AllOrNothing` or a tuple.

A list is loaded in the order of the IDs, up to `Max`. If `Handle` would turn down the same ones in every run, `Max` of them are
enough to keep the rest from ever being loaded. Put such a rule in the specification, so that they are not loaded at all. A row that
cannot be read back, for example because someone changed it by hand, fails the whole list with a `CorruptStateException`. That is on
purpose: skipping it would hide it.

Of several decisions about the same aggregate in one list only the first is saved. The others were made without knowing about
it and would undo it, so they are skipped like a conflict. Jobs that such a handler queues belong to the handler, not to one
of its decisions. They are saved after the whole list, whatever became of each decision.

### More than JSON

A message can take its properties from more than the route, the body and the query string:

```csharp
[Feature(Verb.Post, "/hooks/{source}"), Public]
public static partial class ReceiveHook
{
    public sealed record Command(string Source, [Header("X-Signature")] string Signature, [RawBody] byte[] Body);
}
```

| Write | To read |
|---|---|
| `[Header("X-Tenant")]` | A header, and nothing else. A list takes several values, separated by commas or in several headers |
| `[Cookie("theme")]` | A cookie |
| `IFormFile`, `IReadOnlyList<IFormFile>` | Uploaded files. Everything else then comes from the fields of the same form |
| `Form = true` in `[Feature]` | A form without files |
| `[RawBody]` on a `byte[]`, a `string` or a `Stream` | The body as it was sent. A `string` is decoded as the `Content-Type` says, or else as UTF-8 |
| `Change<T>` | A property that the request may leave out, which is something else than null |

- A header, a cookie or a field of a form that is empty counts as left out, because a browser also sends the fields that nobody has filled in.
- Only the message itself can have these, not a record inside of it. `Change<T>` can be in both.
- ASP.NET Core refuses a form that comes from another site. If the host calls `UseAntiforgery()`, the form also needs a token. Either way
  the answer is a 400. An endpoint for programs, which send no cookies, can turn that off with
  `[RequireAntiforgeryToken(required: false)]`.
- A feature that takes JSON or a form answers a body of another type with a 415. `[Consumes]` names other types. If a request has no body, its
  `Content-Type` does not matter to a feature that takes JSON, unless the feature has a `[Consumes]` or a page of another site sent the request.
- `[RequestSizeLimit]` limits how much can be sent. Except for a `Stream`, the whole body is read before the policies are asked, and before
  anyone knows who the caller is allowed to be. Files wait on the disk of the server if they are large.
- A `Handle` that takes a `Stream` reads it while it arrives. The transaction is only opened for the commit, so a slow client does not hold one.
  It can be read only once, so neither `Idempotent` nor `RetryOnConflict` goes with it.

`Change<T>` makes a feature that understands [JSON Merge Patch](https://www.rfc-editor.org/rfc/rfc7396):

```csharp
[Feature(Verb.Patch, "/profiles/{id}"), Require<SignedIn>]
public static partial class EditProfile
{
    public sealed record Command(ProfileId Id, Change<ProfileName> Name, Change<Note?> Note);

    static Decision<Profile.Active> Handle(Command command, [Load] Profile.Active profile) =>
        profile.Edit(command.Name.Or(profile.Name), command.Note.Or(profile.Note));
}
```

`{ "note": null }` removes the note and leaves the name alone. `{ "name": null }` is a 400, because a `Change<ProfileName>` does not allow null.

### A query that does not fit into the URL

A `Get` feature reads what it is asked for from the URL. If that is too long for it, or must not end up in the logs of a proxy, use the HTTP
method `QUERY`:

```csharp
[Feature(Verb.Query, "/orders/search"), Require<Staff>]
public static partial class SearchOrders
{
    public sealed record Query(IReadOnlyList<ProductId> Products, OrderState? State);
}
```

It reads its message from the body like a `Post`, and never commits, like a `Get`. So a client may repeat it, and [ETags](#etags) answer it with a
304.

- `QUERY` is new. Try out whether every proxy in front of the host lets it through. A page of another site needs a CORS policy that names it.
- No browser sends a form with it, so `Form` and files do not go with it.
- `[OutputCache]` does nothing here, because ASP.NET Core only keeps the answers to `GET` and `HEAD`.

### More than 200 and 204

`Created<T>` and `Accepted<T>` answer with 201 and 202, and say in the `Location` header where to look. The body is only their value:

```csharp
static Created<Response> Respond(Order.Draft order) => new($"/orders/{order.Id}", new(order.Id));
```

The location is the route of a feature. The prefix of a [`Group`](#features) is added, and so is what the host puts in front, such as `/api` or a path base.
Escape what goes into it with `Uri.EscapeDataString` unless it is an ID or a number. `Created` and `Accepted` without a type have no body.

`Accepted` suits a feature that starts a [workflow](#workflows). Its location is a `Get` feature that reads the state of the workflow:

```csharp
static Accepted Respond(Order.Placed order) => new($"/orders/{order.Id}/fulfilment");
```

`Stream = StreamFormat.JsonLines` sends the items of an `IAsyncEnumerable<T>` as soon as they are there, one JSON value in each line. With
`StreamFormat.ServerSentEvents` they are events for the `EventSource` of a browser. Without `Stream` they are one JSON array.

```csharp
[Feature(Verb.Get, "/orders/export", Stream = StreamFormat.JsonLines), Require<Staff>]
public static partial class ExportOrders
{
    static IAsyncEnumerable<Item> Handle(OrdersDb.Reads reads) =>
        reads.Orders.OrderBy(row => row.Id).Select(row => new Item(row.Id, row.State)).AsAsyncEnumerable();
}
```

- Until the first item is there the feature can still answer with an error, also if the enumerable throws an `AccessDeniedException`. After that
  a failure breaks off the response, and the client sees that it is incomplete.
- When the client goes away the `CancellationToken` of `Handle` is cancelled.
- An `SseItem<T>` also has a type, an ID and a time to wait before connecting again. A browser that connects again sends the last ID, which
  `[Header("Last-Event-ID")]` reads.
- An event stream that has nothing to say sends a comment every 15 seconds, so that no proxy closes it. If the first event takes longer than
  that, the response starts without it, and can no longer be an error.
- [Behaviors](extending.md), the trace and the duration of the feature end when `Handle` returns, which is before the first item is read.
- To return the enumerable of a method as a `Result`, write `new Result<IAsyncEnumerable<T>>(items)`. C# has no conversion from an interface.

### Files

A feature that only reads can answer with a file:

```csharp
[Feature(Verb.Get, "/orders/{id}/invoice"), Require<Staff>, Produces("application/pdf")]
public static partial class DownloadInvoice
{
    public sealed record Query(OrderId Id);

    static async Task<Result<FileAnswer>> Handle(Query query, IInvoices invoices, CancellationToken cancellationToken) =>
        await invoices.Print(query.Id, cancellationToken) is { } pdf
            ? FileAnswer.From(pdf, "application/pdf", "invoice.pdf")
            : new Error.NotFound("invoice");
}
```

- With a name the browser saves the file. Without one it shows it, if it can.
- `FileAnswer.From` takes bytes or a `Stream`, which is closed when the response is over.
- Set `ETag` or `LastModified`, `FileAnswer.From(…) with { ETag = version }`, and a client that has the file already gets a 304.
- A client can ask for a part of the file, for example to go on with a download or to skip through a video. A `Stream` that cannot seek is always
  sent as a whole.
- `[Produces]` tells OpenAPI what kind of file it is. Without it the document says `application/octet-stream`.
- The file is the whole response. It cannot be in a record, and a feature that commits answers with a [`Location`](#more-than-200-and-204)
  instead.

### Requests that come twice

A client that gets no answer does not know whether its request was carried out. `Idempotent` lets it ask again:

```csharp
[Feature(Verb.Post, "/payments", Idempotent = true), Require<SignedIn>]
```

It sends an `Idempotency-Key` header with a value of its own choice, such as a new GUID, and the same one when it repeats the request. The
response is saved in the commit of the decision, and whoever repeats the request gets it again. `Handle` does not run then, but the policies
about the user and the message are asked.

- What fails does not use up the key, so the client can correct its request and keep it. A request without a key is a 400.
- Another request with the same key is a 422. The URL, the body and the headers and cookies that the message reads tell whether it is another
  one. So do not read a header that is different every time, such as an ID of the request. In a form only the fields and files count.
- A key belongs to one feature and one caller. That is why `[Public]` does not compile next to it. The caller is known by the name
  identifier, `sub` or `client_id` claim, and one without any of them gets a 403.
- If the same request comes twice at the same moment, `Handle` may run twice. Only one of them commits, and both get its answer. So what
  `Handle` does outside the database can happen twice.
- `Respond` runs before the commit here, because its response is saved with it. The response has to be something that JSON can read again.
- Responses are kept in `work_keys` for a day. `KeepFor = "7.00:00:00"` changes that. They may hold personal data, so do not
  keep them longer than you need. If a release changes the type of the response so that an old one cannot be read, a repeated request gets a
  409 with the code `idempotency.response_lost`.
- Code that calls the feature through its `Handler` sends no key, so nothing is looked up or saved.

### ETags

A client can say in headers what it has already seen. Mark the version in the response with `[ETag]`, and name the one in the
message with `IfMatch`:

```csharp
public sealed record Response(string Title, [ETag] long Version);

public sealed record Command(TicketId Id, string Title, long? Version);

static Decision<Ticket.Open> Handle(Command command, [Load(IfMatch = nameof(Command.Version))] Ticket.Open ticket) => …
```

- A `Get` feature sends `ETag: "5"`. If the client asks again with `If-None-Match: "5"`, it gets a 304 without a body. That saves traffic, not
  the query. The property has to change whenever anything in the response does. The version of an aggregate does not, if the response also
  shows something else.
- `[Load(IfMatch = …)]` is `[Load(Version = …)]` with the version from the `If-Match` header instead of the body. If the aggregate has another one by now, the answer is a 412 and not
  a 409. Everything else is as with any [version that a caller has seen](#the-version-that-a-caller-has-seen).
- `If-Match: *` means any version. It is a 400 if the property is a `long`, or if the aggregate may be missing.
- A weak tag (`W/"5"`) is never the same for `If-Match`. A proxy that compresses responses may make tags weak.
- A decision does not know its new version yet, so a feature that writes cannot return it.
- With `RetryOnConflict` the version is compared again. Without it, someone who is faster in the very moment of the commit causes a 409.

### Cached responses

What everyone asks for and hardly ever changes can stay in memory:

```csharp
[Feature(Verb.Get, "/rooms"), Public, Cached("00:10:00", typeof(Room), typeof(Branch))]
public static partial class ListRooms
```

The response is kept on each host until a commit of the module changes any room or branch, or ten minutes are over. Name every aggregate that
the feature reads. One that `Handle` reads from `Reads`, a store or a `[Load]` and that is missing in the list does not compile.

- It does not matter whether a feature, an event handler, a job or a workflow makes the change. The commit also writes an event
  `ryoiki.changed` to the outbox, which is how other hosts learn of it.
- **On the host that made the change** the next request sees it. **Other hosts can answer with the old response for up to `PollInterval`**,
  also to the user who has just made the change. A cache is wrong for whatever cannot bear that.
- Each message has a response of its own, and so has each language. If several ask for the same thing at once before it is there, the query runs for
  each of them.
- The policies about the user and the message are asked every time. But the response is the same for everyone, so a feature that takes an
  `ICurrentUser`, an `IWorkContext` or the `Handler` of another feature cannot be cached, nor can one with a policy about what is loaded. If an aggregate has a
  [query filter](#rows-that-not-everyone-may-see) that depends on more than the row, such as the branch of the user, the module's database fails when it is
  first used. A filter for what is deleted is fine.
- Only successful responses are kept, as JSON. They take up 64 MB on a host at most. Those that nobody has asked for lately make room:
  `ryoiki.ConfigureCache(cache => cache.MaxBytes = …)`.
- In a trace the feature has the tag `ryoiki.cached` when its response came from memory.

Some things nobody can see for you:

- A service that `Handle` calls may read other aggregates, another module or the current user. The analyzer only looks into the feature.
- Changes made in SQL, with `ExecuteUpdate` or by another application, empty nothing. Neither do the commits of an older release that knows no
  `[Cached]`, while it still runs beside the new one.
- If a feature commits inside a transaction that your own code has begun, the change counts when the event is read, up to `PollInterval` after the end
  of the transaction.
- A host has to listen, as for handlers [on every host](#on-every-host). One with `Enabled = false` keeps nothing, unless it says `EveryHost = true`.

### Only asking

`[Feature(…, ValidateOnly = true)]` lets a form ask whether a request would be accepted, with `?validateOnly=true`. The request is read, `Validate` and the
policies run, and the aggregates are loaded, with their version. The answer is 204, or the error that the real request would get. What `Handle` and
the constraints of the database would say is not known, and [behaviors](extending.md) do not run, so do not use them to keep someone out.
From code call `Handler.Check(message)`.

## Consistency

A decision commits only if everything it rests on is still true. Every aggregate that a feature, event handler or job got
through `[Load]` is checked again at the commit, whether it changed or was only read. If someone else changed one in the
meantime, nothing is saved and the result is a `Conflict`. Decisions that only read the same aggregate do not conflict.

With `EnableRetryOnFailure` EF Core saves again when the connection breaks during a commit. If the first try had been applied
after all, Ryoiki notices that and does not report a conflict with itself. For decisions that raise nothing this takes a row in
`work_keys`, which is deleted after an hour.

A handler can decide about several aggregates of its module by returning a tuple. All of them are saved in one commit, or
none if any decision is rejected:

```csharp
static (Decision<Order.Cancelled>, Decision<Order.Draft>) Handle(
    Command command, [Load(Key = "Id")] Order.Draft order, [Load(Key = "From")] Order.Draft other) =>
    (other.Merge(), order.Take(other));
```

For any number of them, end with `AllOrNothing()`. An `Error` converts to it as well, and `Respond` gets an `IReadOnlyList` of the new
states. It can also be one element of a tuple:

```csharp
static AllOrNothing<Slide.Shown> Handle(Command command, [Load<AnyOf>(Max = 100)] IReadOnlyList<Slide.Shown> slides) =>
    slides.Count == command.Ids.Count
        ? slides.Select(slide => slide.MoveTo(command.Ids.IndexOf(slide.Id))).AllOrNothing()
        : new Error.NotFound("slide");
```

`AnyOf` is a specification of your own that uses `Ids.Contains(slide.Id)`. IDs that match nothing are simply not in the list, so
compare the counts.

Changing the same aggregate twice in one commit is a `Conflict`. The more aggregates a decision involves, the more often it
meets another one, so use this for rules that must hold at every moment, and events for everything that may follow later.
Other modules can only be reached through events.

Not checked are:

- what you read through `Reads`, or asked another module;
- aggregates that match a specification only since it was loaded. If something must be unique, add a unique index when
  [configuring the row](#configuring-rows);
- plain lists of decisions. Each commits on its own, so such a handler can load a list but not a single aggregate next to it.

The check locks the aggregate's row until the commit, so handlers that load the same one briefly wait for each other. Load
what the decision needs, and use `Reads` for anything that may be slightly out of date.

### Starting over

The caller of a feature gets the `Conflict` and decides what to do. If the answer is always "the same again", let the feature do it:

```csharp
[Feature(Verb.Put, "/products/{id}/price", RetryOnConflict = 3), Require<Staff>]
```

It then runs again from loading on, up to three more times. Policies about the state are asked
again, `Validate` and the others are not.

- `Handle` runs again as a whole. What it does outside the database, such as sending an email, happens again as well.
- Only a conflict at the commit counts. A version that the caller has seen (`[Load(Version = …)]`) and that is gone stays a
  `Conflict`, and so does a constraint that has a code of its own.
- Events and jobs need none of this, because whatever fails there is tried again.

### Constraints of the database

What one aggregate cannot know, such as that no other has the same name, is a rule for the database. When it refuses a decision, the
result is a `Conflict`. Give it a code of its own, so that a client can tell what is wrong:

```csharp
protected override void OnRowsConfigured(ModelBuilder builder)
{
    builder.Entity<CouponRow>().HasIndex(row => row.Code).IsUnique()
        .HasConflict("coupon.code_taken", "Another coupon has this code.");
    builder.HasConflict("rooms_overlap", "room.taken", "The room is taken at that time.");
}
```

The second one names a constraint that EF Core does not know. Add it in a migration, here so that no room is reserved twice at the
same time (`btree_gist` is an extension of PostgreSQL):

```sql
ALTER TABLE sales.reservations ADD CONSTRAINT rooms_overlap
    EXCLUDE USING gist (room WITH =, tstzrange(starts_at, ends_at) WITH &&) WHERE (state <> 'Cancelled');
```

In a [configuration class](#configuring-rows) there is `HasConflict` for both as well, on the index and on the row.

Unique and exclusion constraints are a `Conflict` in any case. Any other, such as a check or a foreign key, only if it has a code.
Without one nobody expected it, and it is a 500.

## Modules

A module may reference another module's contracts assembly, never the module. Contracts hold events, the IDs and values they
use, and interfaces for direct questions, such as `IOrderLookup` in the sample.

Nothing commits in two modules at once, on purpose. A payment and the reservation it confirms either belong to one module, and
change in one tuple of decisions, or the reservation follows through an event. If it can refuse, let a workflow undo the payment.
Drawing the line between modules means deciding what must be true at every moment and what may become true a little later.

## Events

Events are saved with the state that raised them and delivered afterwards, **at least once**. Each handler records what it
has processed in the same transaction as its changes:

- What a handler writes to its module's database happens once.
- What it does elsewhere, such as sending an email, can happen twice. Make it idempotent, or queue a job for it.

One host delivers events in the order they were raised, unless one has to be retried: then later ones overtake it. Several
hosts share the work, so an event can also overtake one that another host is still handling. Where the order matters, say what the event
is about:

```csharp
[Event("orders.order-placed", Key = nameof(OrderId))]
public sealed partial record OrderPlaced(OrderId OrderId, Money Total);
```

Then an event waits until all earlier ones with the same key, whatever their name, are done or given up, also if one of them is retried.
All others go on. That holds for the events of one module. See [Order](#order) for its limits. The type of the property counts too, so an
`OrderId` and a `CustomerId` are never the same key. Prefer an ID to a plain number for that reason.

A host handles one event at a time in each module. If each event that needs an order has a key, it can do more:

```csharp
ryoiki.ConfigureWorkers(workers => workers.Events(events => events.Parallelism = 4))
```

Events without a key then overlap and end in any order. `Events` has the same options as a [queue of jobs](#queues).

A failed event is retried with growing delays and is kept as dead after 16 attempts, with the reason in the `failure` column and
its cause in `failure_kind`. That takes about 45 minutes. `WorkerOptions` has the number of attempts and the delay. Each delay
is up to 20 % longer than that, at random (`Jitter`), so that what failed together does not come back together. See [When something
fails](#when-something-fails) for other ways to deal with it, and [Dead work](#dead-work) for what to do afterwards.

Successful rows are kept as well, unless you set `WorkerOptions.KeepDone`. Events and jobs that finished longer ago are then
deleted, and so is the record of what each handler has processed. Choose a time well above the longest retry, a few days for
example. Dead rows stay, except those of recurring jobs (see below), unless you set `WorkerOptions.KeepDead`. The record of which
handlers had already processed a dead event does not stay. If you try such an event again after that time, those handlers run
a second time. A `KeepDead` shorter than `KeepDone` makes that less likely, but does not rule it out: an event that is tried
again and given up again starts its time as dead anew, and the record does not.

When you give an event a new version, keep a handler for the old one until its events are gone. An event whose handlers all
expect another version is retried and then kept as dead. One that nobody handles in any version is simply done.

That matters while a new version is rolled out: an old host that knows no handler for an event is done with it, and a handler
that only the new hosts have never sees it. So deploy the handler of a new event everywhere first, and what raises it after that.

The class name of a handler is its identity. Renaming it while events are in flight can run it twice.

### On every host

A handler runs once, on one of the hosts. What a host keeps in its own memory concerns each of them:

```csharp
[On(EveryHost = true)]
public static partial class ForgetPrice
{
    static void Handle(PriceChanged changed, PriceCache cache) => cache.Remove(changed.Sku);
}
```

Each host reads the events of its modules for itself, so there is no list of hosts that someone has to keep.

- It comes at least once to every host that runs. One that starts gets the events of the last minute and those
  that are not done yet, but nothing older, because its memory is still empty. One that could not reach the database for a while gets what it has missed. Nothing is remembered across a restart.
- It usually comes at once on the host that raised the event, and within `PollInterval` on the others. It does not wait for the handlers that run
  once, or they for it, so do not rely on an order between them.
- What fails is tried again on that host alone, by the same rules as any other handler. When its attempts are over there is only a line in
  the log: nothing is dead, and nobody can retry it. So give what is in the cache an end as well.
- It cannot decide anything, queue a job or have a `GaveUp`, because every host would do that. It has no record in the inbox either.
- A host that only answers requests has caches too, but `Enabled = false` turns this off with the workers. Say
  `workers.EveryHost = true` to leave it on. A host that does neither logs a warning.
- `KeepDone` must be at least a minute, or the host does not start.
- A [transport](extending.md#replaceable-services) of your own does not get these handlers. They always read the database.

### Secrets

An event or job may need something that must not stay, such as the token of an invitation. Mark it:

```csharp
[Event("users.invited")]
public sealed partial record Invited(UserId UserId, [Secret] string Token);
```

It is then stored in a column of its own, and removed in the moment in which the work ends: done, skipped, cancelled, expired or given up. Until
then it is there in plain text, because another attempt needs it. The `Args` of a job can have secrets as well.

- An exception or error often repeats what it is about. So for such work `failure` only has the code or the type of the exception, and
  `GaveUp` gets no more than that.
- [Dead work](#dead-work) has lost its secrets. It can be tried again one by one, with a whole payload that contains them.
- That goes for the database. The log and the trace have exceptions with their whole text, `ToString()` of a record shows every
  property, and the database has its own backups. Whatever your handler saves or raises is up to you.
- A secret can be neither the `Key` nor `[Traced]`, and only be a property of the event or `Args` itself, not of a record in it.
- Work that was stored before you added `[Secret]` is stored as before.

### What goes along

An event or job runs later and elsewhere, without the request that caused it. `IWorkContext` is a service that knows more, in features
as well as in handlers and jobs:

```csharp
static void Handle(OrderPlaced placed, IWorkContext context, ILoggerFactory loggers) =>
    loggers.CreateLogger("Orders").LogInformation("{Customer}, {Request}", context.CausedBy<CustomerId>(), context.CorrelationId);
```

- `CausedBy<TId>()` is the user who was signed in when it all began, or null.
- `CorrelationId` is the same for everything that one request led to. It is the ID of the trace, unless you set another one.
- `context["tenant"] = "blue"` adds a text of your own. All of them together have up to 4000 characters.

They are stored with every event and job that is raised or queued after they were set, and go on to whatever that causes in turn: a job of a
handler, the timeout of a workflow, what `GaveUp` raises. A batch only knows what is the same for all of its jobs.

`ICurrentUser` stays anonymous in the background, and `CausedBy` does not change that. It tells who caused something, for a log or a
greeting, and does not say what that user may do now.

The ID of the user is therefore in the queue tables until the row is deleted. See `KeepDone` and `KeepDead` above if you have to
forget your users.

## Jobs

`Cron` (five fields, in UTC unless there is a `TimeZone`) and `Every` make a job recurring. Each occurrence is queued once across all hosts. The next
occurrence is always queued ahead, so if every host is down that one runs late; later ones are skipped. They are also skipped
while a run is unfinished, so runs of a recurring job do not overlap, and one that fails is tried again before the schedule
goes on. A job without either is queued through its generated `Enqueue` method and runs only if the surrounding change commits.

Of the runs of a recurring job that were given up, only the last is kept as dead, until a later run succeeds.

`[Job("...", Cron = "0 6 * * *", TimeZone = "Europe/Berlin")]` runs at six in Berlin all year. A time in the hour that the clocks
skip in spring runs right after it, and a fixed time in the hour that comes twice in autumn runs once. A host whose workers are on does not
start if it does not know the time zone. A container may need the package `tzdata`, and on Windows a name such as `Europe/Berlin`
needs `InvariantGlobalization` to be off.

Like events, jobs run **at least once**: a worker that dies between a job's commit and reporting it leaves the job to be run
again. Make jobs idempotent. The usual pattern of loading what still needs work does that by itself.

A shutdown cancels the `CancellationToken` of the job that is running. If the job stops because of it, that does not count as
an attempt, and any host can take it again at once.

A job is queued under its name, and a workflow's timeout under the names of the workflow, the state and the method. A job
whose name no host knows is retried, because another host may already have a newer version, and is then kept as dead. So
after renaming or removing one, what was queued before ends up as dead, including the next occurrence of a recurring job.

### Change your mind

With a `Key`, a job can be found again while it waits:

```csharp
[Job("remind-to-pay", Key = nameof(Args.Invoice))]
public static partial class RemindToPay
{
    public sealed record Args(InvoiceId Invoice, string Text);
    // ...
}

RemindToPay.Enqueue(jobs, new(invoice.Id, "Please pay."), due);
RemindToPay.Reschedule(jobs, invoice.Id, later);
RemindToPay.Cancel(jobs, invoice.Id);
```

- All three apply in the same transaction as the decision of the handler. If it is refused or fails to commit, they do nothing.
- `Cancel` and `Reschedule` are about every job of this name and key that has not started, or that waits for another attempt. What
  already runs goes on, and what is dead stays dead. If there is none, they do nothing.
- A cancelled job is kept as done, with the reason in `failure`. One that is moved has all its attempts again.
- The key is an ID, a string, a `Guid`, a whole number, an enum or a `[Value]` of one of these. For several properties, make one that puts them
  together: `public string Both => $"{Invoice}/{Customer}";`. Jobs that were queued before their class had a `Key` have none.

### Order

Jobs with the same name and key never run at the same time, on any host, and those that are due run in the order in which they were queued. Others
run meanwhile, if their queue has a `Parallelism` above 1.

- One that fails holds back the later ones of its key until it succeeds or is given up. With the usual delays that can take 45 minutes. To
  go on sooner, give it up with `[OnError]`, or set fewer `MaxAttempts` for its queue.
- One that is not due yet, or that was moved to a later time, holds back nothing until then.
- With `Unique = true` they do not overlap either, but the newest never waits for an older one to be tried again, because it replaces that one.
- What dead work held back goes on without it. If you try the dead one again later, it runs after them.

The order has limits, because nobody knows what is still to come:

- It is that of the clocks of the hosts that queued the work, to the millisecond. A clock that is behind puts its work too early.
- What is committed late, for example by a long transaction, can come after newer work that has already run.
- Work that does not stop when its lease is over can overlap with the next. [Pass the token on](#queues).

Each job and event with a key costs a few more small commands on the database, so do not set one that you do not need. Those of one key are
only as fast as one after another can be.

### Run it once, or not too late

| | |
|---|---|
| `Unique = true` | Of the jobs with one key only the one queued last runs. The others are skipped, also those that would have been tried again |
| `UniqueFor = "01:00:00"` | After one has succeeded, others with its key are skipped for that long |
| `ExpiresAfter = "00:10:00"` | A job that has not started that long after its time is skipped |

`Unique` is for work that looks at the latest state anyway, such as writing an index after each change. If a new one always arrives
before the last is due, none ever runs. A job that queues itself again counts too: the next one replaces every other that waits.

`UniqueFor` is for work that several sides ask for. Success is recorded in the same commit as what the job decides, so of two that run
at the same moment only one saves its decision. One that fails does not count. As ever, a call to another system is not part of that commit and can happen
twice.

`ExpiresAfter` also works for recurring jobs, and `Reschedule` starts the time anew. A job that has already failed and is still waiting when its time is over is
dead instead of skipped, and raises its `GaveUp` event. A job that never started raises none.

### Pause a schedule

`IOperations`, one for each module, lists its recurring jobs and stops them for a while, on all hosts and also after a restart:

```csharp
var billing = all.Single(operations => operations.Module == "billing"); // IEnumerable<IOperations> all

await billing.Schedules();              // when each one runs next, and when it last succeeded
await billing.Pause("send-invoices");
await billing.Resume("send-invoices");
await billing.Trigger("send-invoices"); // now, and again at its usual time
```

While a job is paused its runs are skipped, and they are not made up for later. `Trigger` works then as well. It is refused while a
run is due or unfinished, because runs of a recurring job do not overlap. If two people trigger it at the same moment, one run may do for both. [`MapRyoikiOperations`](#dead-work) does the same over HTTP.

### How long a job may take

A job must finish within its lease (`WorkerOptions.LeaseDuration`, one minute by default, starting when the job does). Then its
`CancellationToken` is cancelled and it is tried again later, maybe by another worker. The same goes for an event, whose
handlers share one lease. A handler that used it up goes last the next time, so that the others get their turn.

`[Job(Timeout = "00:05:00")]` gives one job more time, or less, whatever its queue allows. 49 days are the most.

### Batches

Many small jobs of one kind are often cheaper together, such as rows for a search index or lines for a report:

```csharp
[Job("index-order", Batch = 100)]
public static partial class IndexOrder
{
    public sealed record Args(OrderId Order);

    static Task<Result> Handle(IReadOnlyList<Args> batch, ISearchIndex index, CancellationToken cancellationToken) => // ...
}
```

They are still queued one by one. A worker takes up to 100 that are due, and does not wait for more. What `Handle` decides is one commit. To load
what it needs, write a static method that makes a specification of the batch, `static ByIds Which(IReadOnlyList<Args> batch) => …`, and load
a list. To change several aggregates return `AllOrNothing()` of the decisions.

- If a batch fails, each of its jobs runs alone at once. So one bad job does not hold back the others, and only that one counts an
  attempt, asks `[OnError]` and raises `GaveUp`. What the batch did outside of the database happens again. If the queue has a limit, each
  of them counts for it.
- A job that has been tried before runs alone, also if its worker died during the batch.
- A batch has one lease, uses one of the slots of its queue, and contains each `Key` at most once.
- What expired or was replaced is left out. `UniqueFor` cannot be combined with it.

### Queues

The jobs of a module run one after another on a host. For work that takes long, or that depends on something slow, name a queue:

```csharp
[Job("send-campaign", Queue = "messaging")]
```

A queue runs beside the other jobs of its module, and beside its events. By default it also runs one job after another. The host
can change that, and the rest of `WorkerOptions` that concerns a single job:

```csharp
ryoiki.ConfigureWorkers(workers => workers.Queue("messaging", queue =>
{
    queue.Parallelism = 4;
    queue.LeaseDuration = TimeSpan.FromMinutes(5);
}))
```

With a `Parallelism` above 1 the jobs of a queue overlap and end in any order. Those that depend on each other need a `Key`, which keeps
[their order](#order). The number is for each host and each module with such jobs. A host claims only as many jobs as it can start at once, so others can take the
rest. The queue belongs to the job, not to what is stored: when a job moves to another queue, what was queued before goes along, and
no migration is needed. Events have no queues. A handler that is slow should queue a job.

A limit is for a system that accepts only so many calls:

```csharp
queue.Limit = new(100, TimeSpan.FromMinutes(1));
```

All hosts share it, but each module has its own. Every attempt counts, and a batch counts once. What has to wait uses up no attempt.
The minute begins with the first job that starts in it, and the next one begins after that. So around its end up to 200 can start in a
short time. If the other side counts more strictly, set half. After a limit a worker looks again at its next poll, so a time much
shorter than `PollInterval` allows less than it says.

**Pass the token on.** Work that hangs and does not
listen to the token holds up everything behind it in its queue, until the host is restarted. It is logged as a warning. Work that is
only slow, and ignores the token, can still finish.

A job that takes its worker down with it is given up after 16 attempts, like one that fails.

## When something fails

Trying again is right for a network that is down, and pointless for a card that has expired. Say so on an event handler, a job
or a workflow:

```csharp
[Job("charge-card")]
[OnError<CardExpiredException>(Reaction.GiveUp)]
[OnError("invoice.cancelled", Reaction.Skip)]
[OnError<HttpRequestException>(Reaction.Pause, For = "00:05:00")]
public static partial class ChargeCard
```

| Reaction | What happens |
|---|---|
| `Retry` | It is tried again, as without a rule |
| `GiveUp` | It is dead at once |
| `Skip` | It counts as done, with the reason in `failure`. What the handler had changed is not saved |
| `Pause` | It is tried again, and until then this host starts nothing else in its queue |

- A rule is about an exception, including those derived from it, or about the code of an `Error`. The most specific exception
  counts, so a `Retry` can make an exception to a wider rule. An exception inside another one is not looked at.
- `ConfigureWorkers` takes the same rules for everything on the host:
  `workers.OnError<HttpRequestException>(Reaction.Pause, TimeSpan.FromMinutes(5))`.
  A rule on the handler or job comes first, also if the one of the host is more specific.
- The handlers of an event do not disturb each other. One that has given up or skipped it is not asked again while another one
  still tries. The event ends as dead if one of them gave it up.
- The queue of an event is the outbox of the module that raised it, so a pause holds back all events of that module.

**A breaker** pauses a queue without a rule, when too much fails in it. Otherwise an outage would use up the attempts of
everything that waits:

```csharp
workers.Breaker = new Breaker(FailureRatio: 0.5, Minimum: 10, Window: TimeSpan.FromMinutes(1), Pause: TimeSpan.FromMinutes(5));
```

`workers.Queue("messaging", queue => queue.Breaker = …)` sets it for one queue. Every host pauses on its own, and forgets it at
a restart. A paused queue is reported by the health check.

**`GaveUp` tells the others.** A static method next to `Handle` makes an event of it, which any module can handle, also a
workflow that has to undo what came before:

```csharp
static ReservationFailed GaveUp(Args args, Failure failure) => new(args.Order, args.Product, failure.Message);
```

It takes the message, the failure, both or neither, and may return null if there is nothing to say. The event is saved together
with the end of the work, so there is neither one without the other. If the method throws, for example because the arguments
cannot be read, the work is dead without an event, and that is logged.

The `Code` of the failure is that of the error or the name of the exception's type. Three codes are Ryoiki's own: `timed_out` if
the last attempt did not end within its lease, `interrupted` if its worker died or its end could not be recorded, and
`gave_up` if nothing more is known. No rule can be about them; such work is always tried again until its attempts run out.

Jobs run at least once, and that has an edge here: a job whose worker dies after its last attempt was saved, but before that was
recorded, is given up although it worked. So let the handler of the event look at the state of things instead of believing it.
An event handler does not have this problem, because it records what it did in the same commit.

## Dead work

What was given up stays, with its data, until someone deals with it. `IOperations` does that as well, for the events and the jobs of
a module:

```csharp
await billing.DeadGroups(WorkType.Job, new());                                    // what failed, why and how often
await billing.Dead(WorkType.Job, new() { Name = "charge-card" }, cursor);         // one page of it
await billing.Retry(WorkType.Job, new DeadFilter { Kind = "bank.closed" });       // again, with all attempts
await billing.Retry(WorkType.Job, id, """{ "Invoice": "0199…", "Amount": 10 }"""); // with corrected arguments
await billing.Discard(WorkType.Job, new() { Until = lastMonth });                 // deletes it
```

- A `DeadFilter` goes by name, cause, time and ID, and all that is set has to fit. `Retry` and `Discard` refuse an empty one. To
  mean everything, set `Until` to now.
- The cause is the code of the error, or the exception and the method it came from. It is `gave_up` if nobody knows, for example
  because no host has a job of that name.
- Of the handlers of an event, only those that gave it up get it again. Those that have handled it do not learn of corrected data.
- Corrected data is checked more strictly than what is stored: values follow their rules, and nothing may be missing, unknown or
  there twice, and a time needs its offset. It is refused if nothing in this process knows how to read it.
- What is given up again raises its `GaveUp` event again.
- A job that is tried again no longer expires.
- Work with a [secret](#secrets) has lost it, which `LacksSecret` says. `Retry` with a filter leaves it dead, and is refused if there is nothing
  else. `Retry` with a payload has to contain the secret again.
- Discarding tells nobody. A workflow whose timeout is discarded waits for it forever.
- `Queues` counts the work of each queue that is not done, and says until when it is paused.

The same over HTTP, for a tool or a page of your own:

```csharp
app.MapRyoikiOperations<OperationsTeam>("/ops");
```

| Request | |
|---|---|
| `GET /ops/queues` | Counts the work of every queue |
| `GET /ops/billing/jobs/dead` | One page. Takes `name`, `kind`, `since`, `until`, `ids`, `cursor`, `size` and `withTotal` |
| `GET /ops/billing/jobs/dead/groups` | The groups. Takes the same filter |
| `POST /ops/billing/jobs/dead/retry` | Takes a filter, such as `{ "kind": "bank.closed" }`, and answers with a `count` |
| `POST /ops/billing/jobs/dead/discard` | The same |
| `POST /ops/billing/jobs/dead/{id}/retry` | Takes nothing, or `{ "payload": { … } }` with all of the corrected data |
| `GET /ops/billing/schedules` | The recurring jobs. See [Pause a schedule](#pause-a-schedule) |
| `POST /ops/billing/schedules/{job}/pause` | Also `resume` and `trigger`. Answers 204, or 409 if it cannot be triggered now |

With `events` instead of `jobs` they are about events. The [policy](#features) is not optional, because the answers contain
whatever is in the data. The result is a `RouteGroupBuilder`, so you can add `RequireAuthorization` or a rate limit. They are not in
the OpenAPI document.

## Workflows

A workflow is an aggregate whose transitions are triggered by `[On]`:

- On a static method, the event starts an instance.
- On a state's method, the event moves it on. The instance is found by the event property of the workflow's ID type; set
  `Key` if there are several.
- `[On(After = "3.00:00:00")]` runs that long after entering the state, unless it has moved on by then. It runs once: a decision
  that returns the same state again does not start the time anew. Use another state for that.
- `[On(At = nameof(ExpiresAt))]` runs at the time that a `DateTimeOffset` property of the state holds, which may also be computed
  from others. Null means that there is no deadline. A decision that changes the time moves the deadline, also within the same
  state, so a method that returns its state with a later time runs again then. If the time has already passed, the method runs at
  once. Two things to know:
  - A method that stays in its state should clear or move the time. If it leaves it as it is, it may run twice, for example after
    a deadline was moved away and back.
  - A computed time is not queued again when a release changes how it is computed, so what already waits would never run. Make the
    time a parameter of the state if the rule may change.

A workflow only changes itself. It affects others by raising events.

If many answers for one workflow can come at once, give their events a [`Key`](#events) with its ID. Then they are handled one after another, on
all hosts. Without it they conflict, and those that lose are tried again after a delay.

### Events that do not fit

An event that arrives too early is retried: the workflow does not exist yet, or only a later state handles it. One that neither
the current state nor any later one handles is kept as dead. If that is no reason to worry, say so:

```csharp
[On(IfMissing = Otherwise.Ignore, IfLate = Otherwise.Ignore)]
public Decision<Travelling> Scan(ParcelScanned scanned) => …
```

An ignored event is done. It is not tried again, and the log and the `inbox` say why.

- `IfMissing` is about an event without an instance. Nobody can tell whether it comes too early or whether there will never be one, so
  do not ignore an event that may overtake the one that starts the workflow. It would be lost.
- `IfLate` is about one that neither the current state nor any later one handles. One that is only too early is still retried.
- Both go for the event, not for the state. If several states handle it, say it on one of them.

### History

With `[Workflow(History = true)]` every step is kept, in the same commit as the step itself. Each module reads its own:

```csharp
reads.ParcelHistory.Where(step => step.WorkflowId == id).OrderBy(step => step.Version)
```

A step has a `FromState` (null for the first one), a `ToState`, the time `At`, and a `Trigger`: the name of the event, or of the job
of a timeout, such as `Parcel.Travelling.Lose`. It is null if your own code saved the step through `IWorkflowStore`. Steps that stay in the same
state count as well. The history begins when you add it to a workflow; steps from before are not made up. A query filter on the
workflow does not cover the rows of its history, so give them one of their own if that matters.

### How long a workflow is kept

Forever, unless you say otherwise. `[Workflow(KeepEnded = "30.00:00:00")]` deletes it with its history and entities 30 days after it has
ended, which is when it enters a state without any method that returns a decision. The workers look for them every minute.

- A state that still waits for something is no end, even if it is a success and nothing usually comes any more: a paid order that can still
  be refunded stays. If it should end some day, give it an `[On(After = …)]` that leads to an end.
- Its handlers have to say what happens `IfMissing` (RYK010), because an event can still arrive after that.
- An event that starts a workflow starts a new one then, with the same ID. Timeouts that the old one left behind do not touch it.
- For workflows that had ended before you added it, the time begins with the first look at them.
- Both options change the schema of the workflow, so they need a migration. Its `Version` begins with a large number then, not with 1.

## Watching it run

Features, events and jobs produce traces and metrics under the name `Telemetry.Name`. An event or job belongs to the trace of
the request that caused it, however much later it runs.

```csharp
builder.Services.AddOpenTelemetry()
    .WithTracing(tracing => tracing.AddSource(Telemetry.Name))
    .WithMetrics(metrics => metrics.AddMeter(Telemetry.Name));
```

| Metric | Measures | Tags |
|---|---|---|
| `ryoiki.feature.duration` | Features, in seconds | `ryoiki.module`, `ryoiki.feature`, `ryoiki.outcome` (`ok`, an error code or `exception`) |
| `ryoiki.work.duration` | Events and jobs, in seconds | `ryoiki.module`, `ryoiki.work`, `ryoiki.outcome` (`done`, `skipped`, `retry`, `dead` or `exception`) |
| `ryoiki.queue.waiting` | Events and jobs that are due, including those that run | `ryoiki.module`, `ryoiki.queue` |
| `ryoiki.queue.dead` | Events and jobs that were given up | `ryoiki.module`, `ryoiki.queue` |

The hosts whose workers are on read the last two from the database every 30 seconds, if someone collects them. All of them
report the same number, so take the maximum and not the sum.

`AddHealthChecks().AddRyoiki()` reports `Degraded` while any module has dead work, or work that is more than five minutes
overdue, or while this host has paused a queue. Work that a [key](#order) or a [limit](#queues) holds back counts as overdue too, so choose a
longer time with `AddRyoiki(overdueAfter: …)` if that is normal for you. Do not use it to decide whether to restart a host: that does not bring a dead
event back.

Mark what you want to find a trace by with `[Traced]`:

```csharp
[Event("orders.order-placed", Key = nameof(OrderId))]
public sealed partial record OrderPlaced([Traced] OrderId OrderId, Money Total);
```

Features, handlers and jobs with that message then have a tag `ryoiki.message.order_id`. A batch has one with all of its values.
It works for texts, numbers, dates, enums, IDs and values in a command, query, event or `Args`. Others can read traces, so leave out
what is personal. What is a [`[Secret]`](#secrets) cannot be traced.

## What is not covered

Analyzers can be suppressed, and reflection or a hand-written `JsonSerializer.Deserialize<Order.Draft>` goes around every
rule. Ryoiki prevents mistakes, not sabotage.

It has no support for event sourcing, a database per tenant, message brokers or Native AOT. The HTTP side only speaks JSON, apart from
forms, files, streams and raw bodies, and has no versions of an API: give a new version a route of its own. The
[comparison with Wolverine](wolverine.md#what-is-not-covered) has the reasons, and the smaller things that are missing. [Gaps](gaps.md) lists what a
real application still has to write itself.

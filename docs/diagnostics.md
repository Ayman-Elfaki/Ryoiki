# Diagnostics

All of these are errors. Together with the compiler's own CS8509 (a `switch` misses a case), which the package also turns
into an error, they enforce what C# alone cannot. Generated code is exempt. Editors offer a fix for RYK002 and RYK012.

| ID | Rule | Typical fix |
|---|---|---|
| <a id="ryk001"></a>RYK001 | States, entities and values are only created or changed by their own type; entities also by an aggregate. A state cannot be wrapped in a `Decision` or removed elsewhere, because its events would be lost | Call a factory, a transition or `Parse` |
| <a id="ryk002"></a>RYK002 | No `default` or `new()` for an ID | `OrderId.New()`, or make it nullable |
| <a id="ryk003"></a>RYK003 | An aggregate is a `closed partial record`. Every record nested in it is a sealed state that passes `Id` on, and no state lives elsewhere | Move helper records out of the aggregate |
| <a id="ryk004"></a>RYK004 | Domain types are immutable all the way down | A parameter instead of a setter; `EntityList`, `NonEmpty` or an immutable collection |
| <a id="ryk005"></a>RYK005 | Every state can be reached from a factory, and methods that are not private return `Decision<State>`, not the bare state. A workflow cannot be removed | Add the transition, or remove the state |
| <a id="ryk006"></a>RYK006 | Only generated code writes rows, tracks them or calls `SaveChanges` | Query with `Reads`, change through decisions |
| <a id="ryk007"></a>RYK007 | A module does not reference another module | Reference its contracts assembly |
| <a id="ryk008"></a>RYK008 | A property has one type across all states, does not use a reserved column name, and can be stored. What a state, entity or value keeps is a parameter of it, because nothing else is saved. What becomes JSON, including events and job arguments, can be read back without loss. No two tables of a module get the same name | Rename it, make it a parameter, refer to another aggregate by ID, or use a sealed record |
| <a id="ryk009"></a>RYK009 | One `[Module]` and at most one database class per assembly. Both are required once something needs them, such as an aggregate or a job. The modules of one host share no module name, event (name and version) or endpoint (verb and route) | Add the missing class, or rename one of the two |
| <a id="ryk010"></a>RYK010 | A feature, handler, job or workflow has a shape that can be wired up | The message says what is missing |
| <a id="ryk011"></a>RYK011 | A specification uses only what SQL can express | See below |
| <a id="ryk012"></a>RYK012 | A feature with a route has a `[Require<...>]` or `[Public]`, not both. `[Public]` does not go with `[Authorize]` either, which it would override. A `[Require<...>]` on the module or on the `Group` of the feature counts as well. Neither of them can be `[Public]` | `Require<SignedIn>`, or a policy of your own |
| <a id="ryk013"></a>RYK013 | The rules of a `[Value]` fit its type and can be met, and its pattern is a valid regular expression | Correct them, or implement `Check` |
| <a id="ryk014"></a>RYK014 | A decision is not ignored. `order.Place(now);` alone changes nothing. One kept in a variable that is never used is not found | Return it, chain with `Then`, or write `_ =` if you mean it |

## RYK010 in detail

Among others, it reports:

- a `Verb.Get` or `Verb.Query` feature, or one with a `Query`, that returns a `Decision` or takes an `IJobScheduler`, because reads never commit;
- a cron expression that could not be run, or that names a day none of its months has, such as `0 0 31 2 *`;
- an `Every`, `After`, `UniqueFor`, `ExpiresAfter` or `KeepEnded` that is not written as `[days.]hours:minutes[:seconds]`. .NET reads `24:00:00` as 24 days and `30` as 30 days, so write `1.00:00:00` for a day;
- an `[On(At = ...)]` that does not name a public `DateTimeOffset` property of its state, or that sets `After` as well;
- a `Key` of a job that its `Args` do not have, or that might be written in two ways or not at all, such as a `decimal`, a time or anything that may be null;
- the same for the `Key` of an event;
- a `Batch` of less than 2, without `Args` or with `UniqueFor`, a `Handle` that takes one message instead of the whole batch or the other way round, and a batch
  that loads by an ID or returns a list of decisions;
- a `Timeout` of more than 49 days;
- a `Unique` or `UniqueFor` without a `Key`, a `TimeZone` without a `Cron`, or an `ExpiresAfter` on a job with neither `Args` nor a schedule;
- an `IfMissing` or `IfLate` on a method that starts a workflow or is a timeout, for an event that also starts the workflow, or that says something else than another state does about the same event;
- an `[On]` of an event handler, not of a method of a workflow, that sets anything but `EveryHost`, such as `After` or `Key`;
- an `[On(EveryHost = true)]` on a method of a workflow, or on a handler that returns a decision, takes an `IJobScheduler`, has a `GaveUp` or handles an event with
  a `[Secret]`, because every host would do the same, or find the secret removed;
- a `[Secret]` on something that is not a property of an event or `Args`, that is also `[Traced]`, or that is the `Key`;
- a `Form` or a file in a `Verb.Query` feature, because no browser sends one with that method;
- a `KeepEnded` on a workflow that never ends;
- a handler of a workflow with `KeepEnded` whose event does not say what happens `IfMissing`, because it can arrive after the workflow was deleted;
- a handler that returns a state instead of a decision, because nothing would be saved;
- an event handler that returns a list of decisions, because they could not commit together with the event. A tuple or `AllOrNothing` can;
- a route placeholder without a matching message property;
- a response of a feature with a route that JSON would not write as it is: a closed or abstract type without `[JsonDerivedType]`,
  a tuple, a public field, `IResult`, a `Stream`, a `BigInteger` or a record that holds a `FileAnswer`. An open record that others derive from is not found, and
  JSON leaves out what they add, so seal your responses;
- a response that may be null, such as `string?`. Return a `Result` with `Error.NotFound`, or a record that holds it;
- a property of a routed message that JSON could not create, such as a closed type or a tuple;
- a message or response with two properties whose names differ only in case, such as `UserID` and `UserId`;
- a feature, handler, job, aggregate, policy or `[Service]` that is generic, private or named like a keyword, or whose message or
  response is private, because generated code could not name it;
- an `IEntityTypeConfiguration` of a generated row that is private, generic, a record or a struct, has no public or internal constructor without
  parameters, or configures several entities, because generated code could not apply it;
- a behavior, on the feature, handler, job or workflow or its module, that is private or whose constraints the message or response does not meet;
- a behavior attribute whose behaviors are all for something else, such as one with an outcome of `Delivery` on a feature, because it would never run;
- a `Validate` that is there twice, does not take the message once, returns anything but violations, or takes a `[Load]`, an `IJobScheduler`, an `IUnitOfWork`
  or a feature that commits, because it only checks;
- a `[Traced]` on something that is not a property of a command, query, event or `Args`, or whose type is more than a single value;
- a default in the message of a `Post`, `Put` or `Patch` feature that JSON cannot write: `default` of a date or another struct,
  `NaN` or infinity. The framework would fail to describe the whole API with it;
- a property of a routed message that can be set but is not a parameter, because a request could not set it;
- a `[Load]` by ID when the message has no property of that type, or several and no `Key`;
- a `Version` or `IfMatch` in a `[Load]` that is not a `long` or `long?` of the message, is on a list or in a background handler, or is never null
  although the aggregate may be;
- a policy about a state that may be null, because there may be nothing to ask about;
- a tuple that holds anything but decisions and `AllOrNothing`, or a `Respond` that does not take every new state;
- a `Respond` that returns a task, a `Result` or a `Decision`, because that itself would be sent as the response;
- a `[Load]` whose specification is about another state, cannot be filled, or loads a list without `Max`;
- a handler that returns a list of decisions but loads a single aggregate, which could change between their commits;
- a feature, event handler or job that commits and takes the `Handler` of a feature that commits as well;
- a policy about a state that the feature also loads as a list, because the policy would not see the list;
- a policy about a state that the feature does not load, because that part of it would never be asked. One about any message, such
  as `IPolicy<object, Order.Draft>`, may also decide about states that other features load;
- a policy on a module or group that decides about more than the user;
- a `Group` on a feature without a route, or one that has no `[FeatureGroup]`, a prefix without a `/` in front, a placeholder in it, or a policy that
  the module cannot use;
- a workflow event without exactly one property of the workflow's ID type;
- a workflow with two handlers for the same event in one state, or two that start it, because only one could be called;
- a workflow that finds itself by a different `Key` for the same event in different states, because the state is not known yet;
- an `[OnError]` without a code, with two rules for the same thing, for a private exception, or on something else than an event handler, a job or a
  workflow, because nothing would ask it. A feature answers its caller instead;
- a `Reaction.Pause` that does not say for how long, or another reaction that does;
- a `GaveUp` that is not static, takes anything but the message and a `Failure`, or returns something else than an event, or one that takes a `Failure` on a feature or workflow, which cannot give up;
- a `RetryOnConflict` on a read, on a feature that returns a plain list of decisions, or that is less than 1;
- an `Idempotent` feature without a route, that only reads, that is `[Public]`, or that returns a plain list of decisions or something that JSON cannot read again; a `KeepFor` that is invalid or not on an `Idempotent` feature;
- a `ValidateOnly` without a route, on a read, or next to a message property of that name;
- a `[Load(IfMatch = …)]` in a feature without a route or that only reads, whose property is also in the route or is read from somewhere else, that sets `Version` as well, or that names another property than a second one does;
- a `[Header]`, `[Cookie]` or `[RawBody]` that is not in the message of a feature with a route, that is next to another one or also in the route, that has the name of another one or none that HTTP allows, or that holds something its place cannot;
- a `[RawBody]` that is a `Stream` on a feature that is `Idempotent` or has a `RetryOnConflict`, because it can be read only once;
- a `Form` or an `IFormFile` without a body to come from, next to a `[RawBody]`, or with a record or dictionary in the same message; an `IFormFile` anywhere but in the message itself;
- a `Change<T>` in a route, a query string, a form or a header, or in a response;
- a `Stream` without a route, on a feature that commits, or that does not return an `IAsyncEnumerable<T>`, and an `SseItem<T>` that is not sent as an event;
- a `Created` or `Accepted` from a read or a feature without a route;
- a `FileAnswer` from a feature that commits or has no route;
- a `[Cached]` on something else than a feature, or on one that commits, has no response, sends a stream or a file, takes an `ICurrentUser`, an
  `IWorkContext` or the `Handler` of another feature, or has a policy about what is loaded; one with an invalid duration, without an aggregate, or with one of another module; one that leaves out an aggregate which the
  feature reads; or one whose message or response JSON cannot restore, also because of a `[JsonIgnore]`;
- an `[ETag]` that is there twice, that is not a whole number, a string, a `Guid`, an enum, an ID or a `[Value]` of one of these, or that is in a type of a feature which it does not answer with;
- two handlers, jobs, events or endpoints with the same name;
- two features with the same verb and route, with the prefix of their group. Different placeholder names or letter case do not make a route different.

## RYK008: what JSON can restore

A record is the safe choice. Among others, the rule reports:

- a class or record with several public constructors, unless it has one without parameters or one is marked with `[JsonConstructor]`;
- a constructor parameter without a public property of the same name and type;
- a `List` or another collection that can change, in a property without `init`. It would come back without what was added to it;
- a public field, and a property that only another constructor can set;
- a type without anything to set, such as `BigInteger` or a struct that hides its value;
- `ImmutableStack`, which would come back in reverse order.

`init` properties are fine in events, job arguments and other JSON. They are not in states and entities, which are created from
their parameters alone. Of a class from another assembly only the public part is known, so some losses are not found there.

## RYK008: column names

A column is named like its property, in snake_case. So `UserID` and `UserId` would both be `user_id`, and `ID` would be the
column of the `Id`. The names `State`, `Version` and `StateVersion` are taken in a state, `ParentId` and `Position` in an entity,
`CreatedAt` and `UpdatedAt` in a state of an aggregate that is `Stamped`, and `EndedAt` in one of a workflow with `KeepEnded`.
A property cannot be named like a keyword either, such as `@class`.

A record with `[Columns]` puts its name in front: `ShipTo` and its `City` become `ship_to_city`, and so would a property `ShipToCity`.

PostgreSQL shortens names to 63 characters. That does no harm, unless two columns or tables of that length begin the same. Creating
the tables fails then.

## RYK008: records in columns

A record with [`[Columns]`](concepts.md#records-in-columns) is created from its parameters, does not derive from another record, and holds only
IDs, values, enums and simple types, such as text, numbers and times. A list or another record in it is refused, and so is a property that is
not a parameter but could be set. At least one parameter must be required. If all of them may be null, a record that is empty and one that is
missing would look the same in the database.

## RYK008: table names

The table of an aggregate or workflow is its name in the plural, and the table of its child entities is its name followed by
the property's: `Cart.Items` is stored in `cart_items`, and so would be an aggregate named `CartItem`. The steps of a workflow
`Parcel` with a `History` are in `parcel_history`. `outbox`, `jobs`,
`inbox`, `work_keys`, `work_locks`, `work_limits` and `work_schedules` belong to the module itself, so an aggregate cannot be named `Job`.

## RYK011 in detail

About the candidate, a specification may use its stored properties, those of a record with `[Columns]`, comparisons, `&&`, `||`, `!`, null checks, `Any`, `All`
and `Count` over child entities, `Contains`, `StartsWith` and `EndsWith` on text, and another specification's
`IsSatisfiedBy`. Everything that does not involve the candidate is evaluated first and sent as a parameter.

`Contains` also works on a list, array or set of values that is not part of the candidate: `Ids.Contains(slide.Id)`. An empty one
matches nothing.

Text is compared by its characters, in SQL and in memory, whatever the language of the server. Only `Length` can differ: .NET counts
most emoji as two, and PostgreSQL as one.

Enums can only be compared with `==` and `!=`. They are stored by name, so SQL would order them alphabetically.

Compare value objects themselves if you can: `line.Sku == Sku`. Their `Value` is for a part of the text, or for calculating:
`line.Sku.Value.StartsWith(Prefix)`.

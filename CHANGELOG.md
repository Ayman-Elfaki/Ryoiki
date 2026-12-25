# Changelog

Nothing has been published yet. Until 1.0, any version may break.

## 0.1.0 (unreleased)

### Breaking

- A feature with a route needs `[Require<TPolicy>]` or `[Public]` (RYK012). Editors offer both as a fix.
- Every module database needs a migration: the queue tables have new columns (such as `trace_parent`, `failure_kind`, `key` and `secret`)
  and other indexes, `inbox` has `outcome`, `reason` and `failure_kind`, and there are four new tables, `work_keys`,
  `work_locks`, `work_limits` and `work_schedules`. An aggregate cannot use these names (RYK008).
- What failed is tried again up to 20 % later than `WorkerOptions.RetryDelay` says. Set `Jitter = 0` for the exact time.
- `EventEnvelope` has `Attempt` and `IsLast`, and an `IEventTransport` that runs handlers itself calls
  `EventSubscription.Handle` instead of `Deliver`. One that wraps another transport has to pass on `GiveUp` as well.
- `EventEnvelope` has a `Context` and a `HasSecret`. An `IEventTransport` that makes envelopes itself has to pass both on.
- The ID of the signed-in user is now stored with every event and job that they cause. Rows without it can still be read.
- An `IBehavior` has the outcome as its second type, `Result<TResponse>` for a feature, and `next` is a `Next<Result<TResponse>>`. So
  `IBehavior<TMessage, TResponse>` becomes `IBehavior<TMessage, Result<TResponse>>`. An attribute that only has such a behavior on an event handler,
  job or workflow is an error, because it never ran there (RYK010).
- `After`, `At` or `Key` in the `[On]` of an event handler is an error, because they only mean something on the methods of a workflow (RYK010).
- `IJobScheduler` has the new methods `Cancel` and `Reschedule`, and `Enqueue` takes a `key` and an `expires`. This only concerns your
  own implementations.
- More code that used to compile and then failed is rejected:
  - a feature with a `Query`, or a `Verb.Get` one, that returns a `Decision` or takes an `IJobScheduler` (RYK010);
  - a cron expression that cannot be run, and two features with the same verb and route (RYK010);
  - state, event or job data that JSON cannot restore, such as abstract types, `object` and tuples (RYK008);
  - rules of a `[Value]` that are invalid or do not fit its type (RYK013).
- Attempts are counted when an event or job starts, not when it is claimed. One that keeps ending its worker is given up
  after `MaxAttempts`.
- An event that only a later state of a workflow handles is retried instead of given up at once. So is an event whose
  handlers all expect another version.
- Everything a handler loads with `[Load]` is checked again at the commit, not only what it changes. A feature can now answer
  409 where it used to succeed, for example when the order it copies is cancelled in the meantime.
- A `Respond` method that does not take the new state is an error instead of being ignored (RYK010).
- A handler that returns a list of decisions can no longer load a single aggregate as well (RYK010).
- A feature, event handler or job that commits can no longer take the `Handler` of another feature that commits (RYK010).
- A `[Job]`, or a handler that takes an `IJobScheduler`, needs a database class in its module (RYK009). Without one it compiled
  but never ran.
- Events and jobs are tried 16 times instead of 8, about 45 minutes in all, so that an outage of a few minutes leaves nothing dead.
- `ConfigureWorkers` throws for values that cannot work, such as a `BatchSize` of 0.
- The `CancellationToken` of an event or job is cancelled when its lease ends, one minute after it started unless you set
  `WorkerOptions.LeaseDuration`. A job that takes longer and passes the token on used to finish if no other host took over.
- A recurring job has one run at a time. While one is unfinished, also because it is retried, later occurrences are skipped.
- More mistakes that used to compile are errors now:
  - two tables of the same name in a module, including `outbox`, `jobs` and `inbox` (RYK008);
  - two modules, events or endpoints of the same name on one host (RYK009);
  - a workflow with two handlers for one event in one state, or with different keys for one event (RYK010);
  - a `Respond` that returns a task, a `Result` or a `Decision` (RYK010);
  - a cron expression for a day that none of its months has, or with `L`, `W` or `#` in a list (RYK010);
  - `with` on an accepted decision, and passing `Rehydrate` or `Raise` as a method (RYK001).
- These compiled and then lost data or did something else:
  - a property of a state, entity or value that can be set but is not a parameter (RYK008). It was never saved;
  - a type in an event, job argument or JSON column that comes back changed or not at all, such as `BigInteger`, a struct with
    public fields, or a class with several constructors (RYK008);
  - an `Every` or `After` such as `24:00:00` or `30`, which meant 24 and 30 days (RYK010);
  - `<`, `>` and casts on an enum in a specification (RYK011). SQL compared the names;
  - a decision that is made and then ignored (RYK014, new).
- Events, job arguments and JSON columns that lack a value are refused, unless it is nullable or has a default. They used to be
  restored with nulls. The same holds for requests, and for nulls inside collections. Enums are stored by name in them; numbers can still be read.
- Requests are read more strictly, so that a value means the same in the query string and in the body, and on every server:
  - a `DateTimeOffset` needs an offset. Without one it was in the time zone of the server;
  - numbers in a query string have no separators for thousands (`1,5` was read as 15), and dates and times are written as in
    JSON (`12:00` was read as noon today, and `30` as 30 days for a `TimeSpan`);
  - `NaN` and infinity are refused, also by a `[Value<double>]`. They ended in a 500 when they were written as JSON;
  - several enum names at once, such as `"Calm, Tense"`, are only accepted for `[Flags]`.
- A message of a feature with a route cannot have a property that can be set but is not a parameter (RYK010). A request could
  not set it, and nobody was told.
- `[Public]` also tells ASP.NET Core to let everyone in. A host with a fallback policy, or with `RequireAuthorization()` on the
  group that the endpoints are in, used to answer 401 there. Use `[Require<SignedIn>]` if that was intended.
- A JSON object with the same property twice is refused with a 400. The first one used to count, or the last one in nested types.
- `FeatureEndpoints.Map` needs to know whether the endpoint is public.
- More that failed at run time, or in generated code, is reported where it is written:
  - a response that JSON would send without some of its data, such as a closed record, a tuple or an `IResult` (RYK010). The client
    got a 200 and never knew;
  - a response that may be null (RYK010);
  - a property of a routed message that JSON cannot create, such as a closed record (RYK010). It was a 500;
  - two columns of the same name, such as `UserID` and `UserId`, and properties named like a keyword (RYK008);
  - generic and private features, handlers, jobs, aggregates, policies and services, and an abstract `[Service]` (RYK010);
  - a behavior whose constraints the feature does not meet (RYK010), and a bound that no number of the type can meet (RYK013).
- Text with a null character is refused, because PostgreSQL cannot store it.
- A 409 from `[Load]` no longer names the state of the aggregate. The log does.
- A `[Load]` parameter that may be null, such as `[Load] Order.Draft? order`, is null if there is none. It used to answer 404 all the same.
- `IAggregateStore` has new methods `Save`, `Guard`, `IsAt` and `Remove`, and `ICurrentUser` a new method `Claims`. Own implementations need
  them. `IModulePump` and `QueueStatus` are in the package and namespace `Ryoiki` now. `IRowMapper.Timeouts` takes the state instead of its name.
- Attributes of ASP.NET Core on a feature, its `Handle` method or its module, such as `[Authorize]`, `[EnableRateLimiting]` or
  `[RequestSizeLimit]`, take effect. They compiled and did nothing. `[Public]` next to `[Authorize]` is an error (RYK012).

### Added

- `[Columns]` on a record stores it in columns of its own instead of as JSON, so queries, pages, indexes and specifications can look into it.
- The [documentation](https://ayman-elfaki.github.io/Ryoiki/) has a guide that starts from the beginning, with diagrams and generated code.
- A feature, event handler or job can change several aggregates in one commit by returning a tuple of decisions.
- `[Load(Key = "...")]` chooses the ID to load by when the message has several of that type.
- An aggregate can be deleted: `this.AsRemoved()` makes a `Decision<Removed<T>>`.
- `decisions.AllOrNothing()` saves any number of decisions in one commit. A plain list still commits them one by one.
- A specification can use `Contains` on a collection of values, for example to load by a list of IDs.
- `[On(At = nameof(ExpiresAt))]` runs a method of a workflow's state at a time that the state itself holds, and that decisions can move.
- `[Job("...", Queue = "...")]` runs a job beside the others, and `ConfigureWorkers(workers => workers.Queue(...))` says how many at once.
- `[Aggregate(Stamped = true)]` keeps when a row was created and last changed.
- `ToPage` reads a sorted query page by page, with a `Cursor` to the next and the previous one.
- IDs can be compared with `<`, `>`, `<=` and `>=`, also in SQL. One made in a later millisecond is greater.
- Queries and specifications can use the `Value` of a value object or ID, to search text or to sum amounts in SQL.
- `[Load(Version = "...")]` compares an aggregate with the version that the caller has seen, and answers 409 if it changed since.
- Traces and metrics under `Telemetry.Name`, and a health check: `AddHealthChecks().AddRyoiki()`.
- `WorkerOptions.KeepDone` deletes finished events and jobs after a while.
- `[Require<TPolicy>]` on a module covers all of its endpoints that are not `[Public]`. It compiled and did nothing.
- A policy can be about any message, or about an interface of several: `IPolicy<object, Order.Draft>`.
- `HasConflict` gives a constraint of the database an error code of its own.
- An `IEntityTypeConfiguration` of a generated row is found and applied without registration, before `OnRowsConfigured`. One that generated code
  could not create is an error (RYK010).
- `ICurrentUser.Claims` returns every value of a claim.
- Rows can be limited to a branch or tenant with a query filter. That worked before, but is documented and tested now.
- `NonEmpty`, `EntityList`, and IDs and values as dictionary keys can be stored as JSON.
- OpenAPI describes the lengths, bounds and patterns of values.
- Code fixes for RYK002 and RYK012, and a link from every rule to its documentation.
- The sample has a web interface, a catalog module, and starts with one command through Aspire.
- A second sample, a restaurant: an exclusion constraint that never promises a table twice, holds that lapse, a waitlist and reminders.
- `Ryoiki.Testing` can `Track` which events and jobs an action causes, let time pass step by step with `RunUntil`, put something else
  in the place of a handler or job, and clear the queues. See `docs/testing.md`.
- `docs/wolverine.md` compares Ryoiki with Wolverine: the terms, the tests for each scenario, and what is missing and why.
- `[OnError<TException>(Reaction.GiveUp)]` and `[OnError("code", Reaction.Skip)]` say what to do about a failure of an event
  handler, job or workflow: `Retry`, `GiveUp`, `Skip` or `Pause`. `ConfigureWorkers(workers => workers.OnError<…>(…))` does so
  for the whole host.
- `GaveUp` next to `Handle` raises an event when an event handler or job is given up.
- `WorkerOptions.Breaker` pauses a queue in which too much fails. The health check reports it.
- `[Feature(…, Idempotent = true)]` answers a repeated request, with the same `Idempotency-Key`, like the first one.
- `[ETag]` and `[Load(IfMatch = "...")]` say in the headers of HTTP what a client has seen, with 304 and 412.
- `[Feature(…, ValidateOnly = true)]` lets a request ask whether it would be accepted.
- `[Header]`, `[Cookie]`, `[Feature(…, Form = true)]`, `IFormFile` and `[RawBody]` fill a message from more than JSON.
- `Change<T>` tells what a request left out from what it set to null, for JSON Merge Patch.
- `Created<T>` and `Accepted<T>` answer with 201 and 202 and a `Location`.
- `[FeatureGroup("/portal")]` gives several endpoints a prefix, policies and attributes of ASP.NET Core in common, also across modules.
- `[Cached("00:10:00", typeof(Room))]` keeps the responses of a feature in memory until a commit changes one of the aggregates it names, on every host.
- `FileAnswer` answers with a file, also in parts, and with a 304 for a client that has it already.
- `docs/gaps.md` lists what a real application needs that Ryoiki does not offer yet.
- `[Feature(…, Stream = StreamFormat.JsonLines)]` sends an `IAsyncEnumerable<T>` as JSON lines, or as server-sent events.
- `[Feature(RetryOnConflict = 3)]` runs a feature again when someone else was faster.
- `IOperations` counts the work in the queues of a module, lists, groups, retries, corrects and discards events and jobs that were given up, and
  `app.MapRyoikiOperations<TPolicy>("/ops")` does so over HTTP. `WorkerOptions.KeepDead` deletes them after a while.
- It also lists, pauses, resumes and triggers recurring jobs, and so does `MapRyoikiOperations`.
- `[Job(Key = nameof(Args.Order))]` generates `Cancel` and `Reschedule` for jobs that still wait. They take part in the commit of the
  handler that calls them.
- `[Job]` has `Unique` and `UniqueFor`, so that jobs with one key do not repeat the same work, `ExpiresAfter` for work that is
  pointless when it is late, and a `TimeZone` for `Cron`.
- Order per key: jobs with the same `Key` never overlap and run in order on all hosts, and so do events with
  `[Event(Key = nameof(OrderId))]`, also when one is retried. `ConfigureWorkers(workers => workers.Events(...))` lets a host handle several
  events at once.
- `[Job(Batch = 100)]` with `Handle(IReadOnlyList<Args> batch)` runs many jobs in one commit. If that fails, each runs alone.
- `Limit` of a queue says how many may start within a time, on all hosts together.
- `[Job(Timeout = "00:05:00")]` gives a job more or less time than its queue does.
- The metrics `ryoiki.queue.waiting` and `ryoiki.queue.dead`.
- `[Behavior]` also works around event handlers, jobs and workflows, whose outcome is a `Delivery`. One behavior can be around all of them and
  features. `next()` includes the commit.
- `IWorkContext` tells an event handler or job who caused it, with an ID that everything of one request has in common, and
  carries short values of your own along.
- `Validate` can take services and be asynchronous. It then runs after the policies about the user and the message.
- `[Traced]` on a property of a message adds it to the trace.
- `[Feature(Verb.Query, "/orders/search")]` answers the HTTP method `QUERY`: a read that takes its query from the body.
- `[On(EveryHost = true)]` runs an event handler on every host, for example to empty a cache. `WorkerOptions.EveryHost` says whether a
  host without workers does so too.
- `[Secret]` on a property of an event or of the `Args` of a job removes it from the database as soon as the work is over, and
  leaves the messages of its failures out.
- `[On(IfMissing = Otherwise.Ignore, IfLate = Otherwise.Ignore)]` lets a workflow ignore an event that finds no instance, or that none of
  its states will handle any more.
- `[Workflow(History = true)]` keeps every step of a workflow with its cause, and `[Workflow(KeepEnded = "30.00:00:00")]` deletes
  workflows some time after they have ended. A workflow that uses one of them needs a migration.

### Faster

- Workers with a long backlog no longer sort all of it for every few events or jobs that they take. No migration is needed.
- A commit only makes the workers look for work if it has queued any. It used to cost several queries for each queue of the module. Work of
  other hosts is found within `PollInterval`, as before, but no longer a little earlier because of an unrelated commit.
- A handler that returns a list of decisions, or saves many aggregates, no longer looks for changes in all of them for each one. JSON columns that
  are still the same are not written again to compare them.
- Each commit of such a list only looks at what its decision has touched, not at everything that is loaded. In the benchmark, 500 decisions take less
  than half the time and allocate 14 to 22 MB instead of 543 MB. If you have added entities of your own to the database class, EF Core still looks at
  everything, because it cannot know when you change them.
- With `EnableRetryOnFailure` a commit looks for changes once instead of three times, or twice if you have added entities of your own.
- Saving a workflow without an `At` no longer restores its previous state first.
- Loading an aggregate by its ID uses a compiled query, and so do the lookups for each event that is handled, for keys and for limits. A load by ID
  allocates about 7 KB less, or 10 KB with two lists of entities.
- A specification is interpreted at first, and only compiled when it is used so much that this is worth it. Compiling took far longer than a
  single check, and one that uses another was compiled again with every check.
- A request with many properties is read in one pass instead of one for each input.

### Fixed

- A new aggregate could not be saved if all of its states have an `ImmutableArray` that is stored as JSON.
- A feature that takes JSON no longer answers a request without a body with a 415 because of its `Content-Type`. PowerShell names one for every
  `POST`, for example.
- A `[Consumes]` on a feature no longer breaks the OpenAPI document, which now has its content types.
- With `EnableRetryOnFailure`, a feature could answer with a conflict although its decision was saved, if the connection broke
  at the end of the commit.
- Hosts that deleted finished work at the same moment could wait for each other until the database stopped one of them, which logged
  an error. Only one of them cleans a queue at a time now.
- `[ResponseCache]` on a feature did nothing, because ASP.NET Core only reads it in controllers. Its headers are written now.
- Generic types in OpenAPI, such as a `Page<Item>` in two features, shared a name that did not say which `Item` it was about.
- A state could not have a property named `Position` or `ParentId`, although only the rows of entities have such columns (RYK008).
- `Min` and `Max` of a `[Value]` were compared as `double`. A `long` or `decimal` slightly above its maximum passed, and a `float`
  equal to it could fail. An infinite bound did not compile, and the OpenAPI document rounded long ones.
- The messages about them used the decimal separator of the server's language.
- `StartsWith` and `EndsWith` in a specification went by the server's language in memory, but not in SQL.
- One decision in a list that the database refused, for example because of a constraint, ended the whole job. It was the first
  again in the next run, so what came after it was never reached. It is logged and skipped now, and an outage still ends the run.
- A route constraint with escaped braces, such as `{code:regex(^\d{{3}}$)}`, was refused as malformed.
- Names like `@event` broke generated code in a `[Load]` and in the methods and keys of a workflow.
- Two decisions about the same aggregate in one list were both saved, and the second silently undid the first. Only the first
  is saved now.
- A feature that called another one while it worked on the same aggregate silently undid that change. That is a conflict now.
- Jobs queued by a handler that returns a list of decisions were lost when one of the decisions met a conflict.
- A job or event handler that hung stopped all jobs or events of its module on that host, and then on the next one.
- A recurring job that kept failing left a dead row for every occurrence. Only the last is kept, until a later run succeeds.
- Default values of message parameters were ignored: `int Size = 20` was required, and `string? Sort = "name"` became null.
- Properties outside the parameters of a record inside a message were dropped.
- A shutdown counted as a failed attempt of the work it interrupted, so a long job could be given up without ever failing. The
  attempt is given back now, and the lease is released.
- A job that a host did not know was dead at once, even if it came from a newer version that was just being rolled out. It is
  retried now.
- Moving a child entity to another parent threw, for example a card to another column, or to another board that was saved first.
- A workflow that handled two events with the same simple name did not compile.
- Lists in a request other than `IReadOnlyList`, such as arrays, `List` and `ImmutableArray`, could contain nulls and empty IDs.
  They are checked item by item now, can be read from a query string, and may be nested.
- A request with half an escaped character in a property name, or with text on which the pattern of a `[Value]` times out, was
  answered with 500.
- A `[Value<DateTimeOffset>]` or a `DateTime` could only be saved to PostgreSQL if it was in UTC. A `DateTime` is converted now,
  unless its column type was chosen.
- An aggregate with several lists of entities could be loaded half from before and half from after someone else's change.
- What a feature had staged before it threw was saved by the next commit in the same scope.
- A tuple of states could be turned into decisions outside their aggregate (RYK001).
- Two decisions that each loaded what the other changed could both commit, although either ruled the other out.
- What an exclusion constraint refused was an unexpected error. It is a conflict now.
- A deadlock in the database was an unexpected error. It is a conflict now.
- A policy about a state was only asked about the first aggregate loaded in it, and one with several policy interfaces was
  only asked through the first. Now every one is checked. A policy about a state that is also loaded as a list is rejected
  (RYK010), because it would not see the list, and so is one about a state that is not loaded.
- One job with an invalid cron expression stopped all jobs and workflow timeouts of its module.
- A batch of events or jobs shared one lease, so the last ones could run twice.
- Events of one decision could arrive in a different order than they were raised.
- Behaviors did not see a caller being denied by `ICurrentUser.Id`.
- Loading one aggregate and creating another of the same type failed.
- Work that finished during a shutdown ran again, and a timeout while polling could stop the host.
- Column names chosen in `OnRowsConfigured` were overwritten.
- An application that got `Microsoft.AspNetCore.OpenApi` only through Ryoiki could not call `AddOpenApi`.
